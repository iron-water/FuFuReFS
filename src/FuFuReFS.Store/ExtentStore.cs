using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

/// <summary>Tuning for newly produced extents. The value is not part of the format: every manifest records its own
/// slices, so a store can be reopened with a different target size.</summary>
public sealed record ExtentOptions
{
    /// <summary>Target byte size of one extent produced by Put or by replacement bytes. Every extent is a whole
    /// number of chunks and never exceeds this bound. Must be positive.</summary>
    public int ExtentBytes { get; init; } = 4 << 20;
}

/// <summary>Root of one logical file: the whole-file SHA-256 and byte length together with the immutable extent
/// manifest that reproduces them. NewBytes counts only the chunk bytes written by the operation that produced
/// the root; bytes served by reused extents are excluded.</summary>
public sealed record ExtentFile(string FileId, string Sha256, long Length, string ManifestId, int Extents)
{
    public long NewBytes { get; init; }
}

/// <summary>Outcome of a sweep given live file identifiers: removed counts unreachable objects only, kept counts
/// the live objects this call examined.</summary>
public sealed record ExtentCollection(int RemovedFiles, int RemovedManifests, int RemovedRecipes, int RemovedChunks, long RemovedChunkBytes)
{
    public int KeptFiles { get; init; }
    public int KeptManifests { get; init; }
    public int KeptChunks { get; init; }
}

/// <summary>Private file root binding: one file identifier points at its current manifest.</summary>
internal sealed record ExtentBinding(string FileId, string ManifestId);

/// <summary>Private, persistent, content-defined extent files over a ChunkStore. A file is a content-addressed
/// immutable manifest of extent slices: an extent is a contiguous slice of an immutable chunk recipe, so a range
/// replacement chunks only new bytes, trims boundary extents at chunk boundaries and reuses every retained slice.
/// The whole-file SHA-256 is never assembled from other digests; it is accumulated while content is read once, and
/// verified by streaming the composed content back. Operations serialize through the chunk store gate, and the
/// root binding is published last, so interruption at any point leaves at most unreachable objects for Collect.</summary>
public sealed partial class ExtentStore
{
    private const string Format = "FuFuReFS.Extents/1";
    private readonly string root;
    private readonly ChunkStore chunks;
    private readonly int extentBytes;

    public ExtentStore(string root, ExtentOptions? options = null)
    {
        options ??= new();
        if (options.ExtentBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "Extent size must be positive.");
        extentBytes = options.ExtentBytes;
        this.root = ReFS.PrivateDirectory(root);
        // The chunk store must open first: on first creation it accepts only its own lock file.
        chunks = new ChunkStore(this.root, extentRoots: true);
        using var gate = chunks.Gate(default);
        ReFS.PrivateDirectory(ExtentsArea);
        ReFS.PrivateDirectory(FilesArea);
        string format = Path.Combine(ExtentsArea, "format");
        if (!File.Exists(format)) SnapshotStore.Write(format, Format, false);
        if (SnapshotStore.Read<string>(format) != Format) throw new InvalidDataException("Incompatible extent format.");
    }

    /// <summary>Store directory, which also holds the chunk and recipe areas.</summary>
    public string Root => root;

    private string ExtentsArea => Path.Combine(root, "extents");
    private string FilesArea => Path.Combine(root, "files");

    private static void ValidateId(string fileId) => ArgumentException.ThrowIfNullOrEmpty(fileId);

    private static string RootKey(string fileId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileId)));

    private string RootPath(string fileId)
    {
        ReFS.NoLinks(FilesArea);
        return Path.Combine(FilesArea, RootKey(fileId));
    }

    private string ManifestPath(string manifestId, bool create)
    {
        if (!ReFS.IsDigest(manifestId)) throw new InvalidDataException("Invalid manifest name.");
        string dir = Path.Combine(ExtentsArea, manifestId[..2]);
        if (create) ReFS.PrivateDirectory(dir);
        string path = Path.Combine(dir, manifestId);
        if (File.Exists(path)) ReFS.NoLinks(path);
        return path;
    }

    private ExtentManifest LoadManifest(string manifestId, CancellationToken ct)
    {
        string path = ManifestPath(manifestId, false);
        if (!File.Exists(path)) throw new FileNotFoundException("Unknown extent manifest: " + manifestId);
        ct.ThrowIfCancellationRequested();
        return ExtentManifestCodec.Decode(File.ReadAllBytes(path), manifestId);
    }

    // Writes an immutable manifest under its content address. An existing object must still hash to its name.
    private ExtentManifest PublishManifest(string sha256, IReadOnlyList<ExtentSpan> spans, CancellationToken ct)
    {
        long length = LengthOf(spans);
        byte[] bytes = ExtentManifestCodec.Encode(sha256, length, spans, out string manifestId);
        string path = ManifestPath(manifestId, true);
        if (File.Exists(path))
        {
            if (ReFS.HashFile(path, ct) != manifestId) throw new InvalidDataException("Damaged existing manifest: " + manifestId);
        }
        else AtomicFiles.Write(path, file => file.Write(bytes), false);
        return new ExtentManifest(manifestId, sha256, length, Array.AsReadOnly(spans.ToArray()));
    }

    private ExtentFile PublishRoot(string fileId, ExtentManifest manifest, long newBytes)
    {
        string path = RootPath(fileId);
        if (File.Exists(path)) ReFS.NoLinks(path);
        SnapshotStore.Write(path, new ExtentBinding(fileId, manifest.ManifestId), true);
        return Describe(fileId, manifest) with { NewBytes = newBytes };
    }

    private static ExtentFile Describe(string fileId, ExtentManifest manifest) =>
        new(fileId, manifest.Sha256, manifest.Length, manifest.ManifestId, manifest.Spans.Count);

    private (ExtentFile File, ExtentManifest Manifest) Resolve(string fileId, CancellationToken ct)
    {
        string path = RootPath(fileId);
        if (!File.Exists(path)) throw new FileNotFoundException("Unknown extent file: " + fileId);
        var binding = SnapshotStore.Read<ExtentBinding>(path);
        if (binding.FileId != fileId || !ReFS.IsDigest(binding.ManifestId))
            throw new InvalidDataException("Invalid extent file root.");
        var manifest = LoadManifest(binding.ManifestId, ct);
        return (Describe(fileId, manifest), manifest);
    }

    /// <summary>Replaces the file root with extents built from the remaining input. The whole-file SHA-256 is
    /// accumulated while the input is consumed once; before the root is published the stored extents are read back
    /// and their SHA-256 and length must equal the input. A previous root of the same identifier becomes
    /// unreachable and is reclaimed by Collect.</summary>
    public ExtentFile Put(string fileId, Stream input, CancellationToken ct = default)
    {
        ValidateId(fileId);
        ArgumentNullException.ThrowIfNull(input);
        using var gate = chunks.Gate(ct);
        using var reader = new ExtentHashReader(input);
        var spans = AppendExtents(reader, ct, out long added);
        string sha256 = reader.Finish();
        long length = LengthOf(spans);
        if (length != reader.Consumed) throw new InvalidDataException("Chunked extents do not cover the input.");
        // Stream the stored extents back before the root becomes visible: the whole-file digest and length must
        // equal what the input produced, never a value folded together from extent digests.
        var stored = Replay(null, spans, Stream.Null, ct);
        if (stored.Sha256 != sha256 || stored.Length != length)
            throw new InvalidDataException("Stored extents do not reproduce the input.");
        var manifest = PublishManifest(sha256, spans, ct);
        return PublishRoot(fileId, manifest, added);
    }

    private static long LengthOf(IReadOnlyList<ExtentSpan> spans)
    {
        long length = 0;
        foreach (var span in spans) length = checked(length + span.Length);
        return length;
    }

    /// <summary>Publishes a second file identifier that names the same immutable manifest, without copying chunks
    /// or manifests, so the source and its other versions stay untouched. Branch a stored file with it before
    /// ReplaceRange edits the new result root; later collection must keep every wanted identifier live. An
    /// existing root of the result identifier is replaced.</summary>
    public ExtentFile Fork(string sourceFileId, string resultFileId, CancellationToken ct = default)
    {
        ValidateId(sourceFileId);
        ValidateId(resultFileId);
        using var gate = chunks.Gate(ct);
        var (_, manifest) = Resolve(sourceFileId, ct);
        return PublishRoot(resultFileId, manifest, 0);
    }

    // Splits the remaining content into extents of at most extentBytes bytes and stores each through the chunk
    // store. Chunking restarts at every extent boundary, so no extent depends on another.
    private List<ExtentSpan> AppendExtents(Stream content, CancellationToken ct, out long added)
    {
        var spans = new List<ExtentSpan>();
        added = 0;
        int lookahead = content.ReadByte();
        while (lookahead >= 0)
        {
            ct.ThrowIfCancellationRequested();
            var limited = new ExtentLimitStream(content, extentBytes, (byte)lookahead);
            var receipt = chunks.PutLocked(limited, ct);
            if (receipt.Length <= 0 || receipt.ChunkCount <= 0) throw new InvalidDataException("Chunk store returned an empty extent.");
            spans.Add(new ExtentSpan(receipt.Sha256, 0, receipt.ChunkCount, receipt.Length, receipt.MerkleRoot));
            added = checked(added + receipt.NewBytes);
            lookahead = limited.LimitReached ? content.ReadByte() : -1;
        }
        return spans;
    }

    /// <summary>Returns the stored root of one file, or null when the identifier has no root.</summary>
    public ExtentFile? Find(string fileId, CancellationToken ct = default)
    {
        ValidateId(fileId);
        using var gate = chunks.Gate(ct);
        return File.Exists(RootPath(fileId)) ? Resolve(fileId, ct).File : null;
    }

    /// <summary>Returns the stored root of one file. Throws FileNotFoundException when the identifier has none.</summary>
    public ExtentFile Get(string fileId, CancellationToken ct = default)
    {
        ValidateId(fileId);
        using var gate = chunks.Gate(ct);
        return Resolve(fileId, ct).File;
    }

    /// <summary>Loads a content-addressed extent manifest, verifying that its identifier is the SHA-256 of its
    /// bytes and that all spans are structurally valid. Throws FileNotFoundException when it is absent.</summary>
    public ExtentManifest Manifest(string manifestId, CancellationToken ct = default)
    {
        using var gate = chunks.Gate(ct);
        return LoadManifest(manifestId, ct);
    }
}
