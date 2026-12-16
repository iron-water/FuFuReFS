using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

/// <summary>NewBytes counts only new content bytes, not recipe, filesystem or temporary storage overhead.</summary>
public sealed record ChunkReceipt(string Sha256, long Length, string MerkleRoot, int ChunkCount, long NewBytes);
public sealed record ChunkCollection(int RemovedRecipes, int RemovedChunks, long RemovedChunkBytes);

/// <summary>Private, persistent, content-defined chunk storage. Receipts are external roots. Coordinate
/// publication of those roots and Collect under the caller's own lock. Operations serialize across processes.</summary>
public sealed partial class ChunkStore
{
    private const string Format = "FuFuReFS.Chunks/1";
    private const int Min = 64 << 10, Max = 1 << 20, RecordSize = 36;
    private readonly string root;
    private static readonly ulong[] Gear = MakeGear();

    public ChunkStore(string root)
    {
        this.root = ReFS.PrivateDirectory(root);
        using var gate = Lock(default);
        string format = Path.Combine(this.root, "format");
        if (!File.Exists(format))
        {
            if (Directory.EnumerateFileSystemEntries(this.root).Any(p => Path.GetFileName(p) != ".chunks.lock"))
                throw new IOException("Chunk store requires a private empty directory.");
            SnapshotStore.Write(format, Format, false);
        }
        if (SnapshotStore.Read<string>(format) != Format) throw new InvalidDataException("Incompatible chunk format.");
        ReFS.PrivateDirectory(Path.Combine(this.root, "chunks"));
        ReFS.PrivateDirectory(Path.Combine(this.root, "recipes"));
    }

    private FileStream Lock(CancellationToken ct)
    {
        ReFS.NoLinks(root);
        string file = Path.Combine(root, ".chunks.lock");
        if (File.Exists(file)) ReFS.NoLinks(file);
        return AtomicFiles.Lock(file, ct);
    }

    private string ObjectPath(string area, string sha, bool create)
    {
        if (!ReFS.IsDigest(sha)) throw new InvalidDataException("Invalid object name.");
        string dir = Path.Combine(root, area, sha[..2]);
        if (create) ReFS.PrivateDirectory(dir);
        string path = Path.Combine(dir, sha);
        if (!create || File.Exists(path)) ReFS.NoLinks(path);
        return path;
    }

    /// <summary>Consumes the remaining stream once, including short reads. No seeking, closing or whole-file buffering.</summary>
    public ChunkReceipt Put(Stream input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var gate = Lock(ct);
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var recipeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var merkle = new Merkle();
        string temp = Path.Combine(root, $".recipe-{Guid.NewGuid():N}.tmp");
        // Most inputs occupy at most one chunk. Rechecking a retained small file should not create
        // and immediately delete a scratch file. Only multi-chunk recipes spill to disk.
        byte[] first = new byte[RecordSize];
        FileStream? recipe = null;
        byte[] chunk = ArrayPool<byte>.Shared.Rent(Max);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 << 10);
        // Only independent immutable objects overlap. Merkle ordering, the input stream and the
        // final atomic recipe publication stay on this thread. Never hold more than eight chunks.
        int width = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var pending = new List<(string Digest, byte[] Bytes, int Length)>(width);
        try
        {
            long added = 0;
            int size = 0;
            ulong gear = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, buffer.Length);
                if (n == 0) break;
                fileHash.AppendData(buffer, 0, n);
                int start = 0;
                for (int i = 0; i < n; i++)
                {
                    int length = size + i + 1 - start;
                    // Older input has completely shifted out of the 64-bit gear at the first eligible cut.
                    if (length <= Min - 64) { i += Math.Min(Min - 64 - length, n - i - 1); continue; }
                    gear = unchecked((gear << 1) + Gear[buffer[i]]);
                    if (length < Max && (length < Min || (gear & 0x3FFFF) != 0)) continue;
                    buffer.AsSpan(start, i + 1 - start).CopyTo(chunk.AsSpan(size));
                    StoreChunk(length);
                    gear = 0;
                    size = 0;
                    start = i + 1;
                }
                buffer.AsSpan(start, n - start).CopyTo(chunk.AsSpan(size));
                size += n - start;
            }
            if (size > 0) StoreChunk(size);
            Drain();
            string sha = Convert.ToHexString(fileHash.GetHashAndReset());
            var receipt = new ChunkReceipt(sha, merkle.Length, merkle.Root(), merkle.Count, added);
            string target = ObjectPath("recipes", sha, true);
            string expected = Convert.ToHexString(recipeHash.GetHashAndReset());
            ct.ThrowIfCancellationRequested();
            if (File.Exists(target))
            {
                if (ReFS.HashFile(target, ct) != expected) throw new InvalidDataException("Damaged existing recipe: " + sha);
            }
            else if (recipe == null)
            {
                int count = merkle.Count * RecordSize;
                AtomicFiles.Write(target, file => file.Write(first, 0, count), false);
                if (ReFS.HashFile(target, ct) != expected) throw new InvalidDataException("Stored recipe mismatch.");
            }
            else
            {
                recipe.Flush(true);
                recipe.Position = 0;
                if (ReFS.HashFile(recipe, ct, out _) != expected) throw new InvalidDataException("Staged recipe mismatch.");
                recipe.Dispose();
                ct.ThrowIfCancellationRequested();
                File.Move(temp, target);
            }
            return receipt;

            void StoreChunk(int length)
            {
                ct.ThrowIfCancellationRequested();
                Span<byte> record = stackalloc byte[RecordSize];
                BinaryPrimitives.WriteInt32LittleEndian(record, length);
                SHA256.HashData(chunk.AsSpan(0, length), record[4..]);
                string digest = Convert.ToHexString(record[4..]);
                if (!pending.Exists(p => p.Digest == digest))
                {
                    var next = ArrayPool<byte>.Shared.Rent(Max);
                    pending.Add((digest, chunk, length));
                    chunk = next;
                    if (pending.Count == width) Drain();
                }
                merkle.Add(record);
                recipeHash.AppendData(record);
                if (merkle.Count == 1) record.CopyTo(first);
                else
                {
                    if (recipe == null)
                    {
                        recipe = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                        recipe.Write(first);
                    }
                    recipe.Write(record);
                }
            }

            void Drain()
            {
                if (pending.Count == 0) return;
                if (pending.Count == 1) Save(0);
                else
                {
                    try
                    {
                        Parallel.For(0, pending.Count,
                            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = width }, Save);
                    }
                    catch (AggregateException e) when (e.InnerExceptions.All(error => error is InvalidDataException))
                    { throw new InvalidDataException("Damaged stored chunks.", e); }
                }
                foreach (var job in pending) ArrayPool<byte>.Shared.Return(job.Bytes);
                pending.Clear();
            }

            void Save(int index)
            {
                ct.ThrowIfCancellationRequested();
                var (digest, contents, length) = pending[index];
                string path = ObjectPath("chunks", digest, true);
                if (!File.Exists(path))
                {
                    AtomicFiles.Write(path, file => file.Write(contents, 0, length), false);
                    Interlocked.Add(ref added, length);
                }
                if (ReFS.HashFile(path, ct, out long actual) != digest || actual != length)
                    throw new InvalidDataException("Stored chunk mismatch: " + digest);
            }
        }
        finally
        {
            foreach (var job in pending) ArrayPool<byte>.Shared.Return(job.Bytes);
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(chunk);
            if (recipe != null)
            {
                recipe.Dispose();
                File.Delete(temp);
            }
        }
    }

    /// <summary>Verifies each chunk before emitting it, then the ordered Merkle root and original SHA-256.
    /// Use a staging stream for atomic restore: an error can leave a verified prefix in the output.</summary>
    public void CopyTo(ChunkReceipt receipt, Stream output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        using var gate = Lock(ct);
        Replay(receipt, output, null, ct);
    }

    private void Replay(ChunkReceipt r, Stream output, HashSet<string>? mark, CancellationToken ct)
    {
        if (r == null || !ReFS.IsDigest(r.Sha256) || !ReFS.IsDigest(r.MerkleRoot) || r.ChunkCount < 0 ||
            r.Length < 0 || r.NewBytes < 0 || r.NewBytes > r.Length || r.Length > (long)r.ChunkCount * Max ||
            r.ChunkCount > 0 && r.Length <= (r.ChunkCount - 1L) * Min) throw new InvalidDataException("Invalid receipt.");
        using var recipe = File.OpenRead(ObjectPath("recipes", r.Sha256, false));
        if (recipe.Length != RecordSize * (long)r.ChunkCount) throw new InvalidDataException("Invalid recipe length.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var merkle = new Merkle();
        byte[] data = ArrayPool<byte>.Shared.Rent((int)Math.Min(Max, r.Length));
        Span<byte> record = stackalloc byte[RecordSize];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            for (int i = 0; i < r.ChunkCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                recipe.ReadExactly(record);
                int size = BinaryPrimitives.ReadInt32LittleEndian(record);
                if (size <= 0 || size > Max || size > r.Length - merkle.Length || size < Min && i + 1 < r.ChunkCount)
                    throw new InvalidDataException("Invalid chunk length.");
                string id = Convert.ToHexString(record[4..]);
                var bytes = data.AsSpan(0, size);
                using (var chunk = File.OpenRead(ObjectPath("chunks", id, false)))
                {
                    if (chunk.Length != size) throw new InvalidDataException("Truncated chunk: " + id);
                    chunk.ReadExactly(bytes);
                }
                SHA256.HashData(bytes, digest);
                if (!digest.SequenceEqual(record[4..])) throw new InvalidDataException("Damaged chunk: " + id);
                hash.AppendData(bytes);
                merkle.Add(record);
                mark?.Add(id);
                output.Write(bytes);
            }
            ct.ThrowIfCancellationRequested();
            if (merkle.Length != r.Length || merkle.Root() != r.MerkleRoot || Convert.ToHexString(hash.GetHashAndReset()) != r.Sha256)
                throw new InvalidDataException("Invalid file digest or Merkle root: " + r.Sha256);
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    /// <summary>Verify all retained roots before sweeping. Recipes are retired first, so interruption can only leak objects.</summary>
    public ChunkCollection Collect(IEnumerable<ChunkReceipt> keep, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keep);
        using var gate = Lock(ct);
        var recipes = new HashSet<string>(StringComparer.Ordinal);
        var chunks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var receipt in keep)
        {
            ct.ThrowIfCancellationRequested();
            Replay(receipt, Stream.Null, chunks, ct);
            recipes.Add(receipt.Sha256);
        }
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
