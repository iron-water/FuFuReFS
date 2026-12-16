namespace FuFuReFS.Store;

public sealed partial class ExtentStore
{
    /// <summary>Verifies every extent and the whole-file SHA-256 while copying the current file to output. An error
    /// can leave a verified prefix in the output; use a staging stream for atomic restore.</summary>
    public void CopyTo(string fileId, Stream output, CancellationToken ct = default)
    {
        ValidateId(fileId);
        ArgumentNullException.ThrowIfNull(output);
        using var gate = chunks.Gate(ct);
        Copy(Resolve(fileId, ct).Manifest, output, ct);
    }

    /// <summary>Verifies and copies the version named by an earlier root, even after the file root moved on. The
    /// manifest must still exist, which requires the Collect overload that retains extra manifests.</summary>
    public void CopyTo(ExtentFile file, Stream output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(output);
        using var gate = chunks.Gate(ct);
        Copy(ManifestOf(file, ct), output, ct);
    }

    /// <summary>Copies bytes [offset, offset+count) of the current file. Every slice touched is authenticated by its
    /// manifest root and every chunk read is verified; a partial read cannot verify the whole-file SHA-256. Returns
    /// the number of bytes written; ranges outside the file are rejected.</summary>
    public long ReadRange(string fileId, long offset, long count, Stream output, CancellationToken ct = default)
    {
        ValidateId(fileId);
        ArgumentNullException.ThrowIfNull(output);
        using var gate = chunks.Gate(ct);
        return Read(Resolve(fileId, ct).Manifest, offset, count, output, ct);
    }

    /// <summary>Copies a byte range of the version named by an earlier root, with the same verification limits as
    /// the current-file overload.</summary>
    public long ReadRange(ExtentFile file, long offset, long count, Stream output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(output);
        using var gate = chunks.Gate(ct);
        return Read(ManifestOf(file, ct), offset, count, output, ct);
    }

    /// <summary>Streams the whole current file back, verifying every extent and the whole-file SHA-256, and returns
    /// the verified root.</summary>
    public ExtentFile Verify(string fileId, CancellationToken ct = default)
    {
        ValidateId(fileId);
        using var gate = chunks.Gate(ct);
        var (file, manifest) = Resolve(fileId, ct);
        Copy(manifest, Stream.Null, ct);
        return file;
    }

    // Only the private compact overlay uses this path. Its caller already holds a pin against
    // collection and every edit uses a fresh root ID. A concurrent Put can only add immutable
    // objects, so a slow input stream need not block a reader of a previously committed ID.
    internal void CopyDraft(CompactEntry item, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(output);
        var (file, manifest) = Resolve(item.ExtentId!, ct);
        if (file.Length != item.Length || file.Sha256 != item.Sha256)
            throw new InvalidDataException("Compact extent binding mismatch.");
        Copy(manifest, output, ct);
    }

    private ExtentManifest ManifestOf(ExtentFile file, CancellationToken ct)
    {
        var manifest = LoadManifest(file.ManifestId, ct);
        if (manifest.Sha256 != file.Sha256 || manifest.Length != file.Length)
            throw new InvalidDataException("Extent file root does not match its manifest.");
        return manifest;
    }

    private void Copy(ExtentManifest manifest, Stream output, CancellationToken ct)
    {
        var (sha256, length) = Replay(null, manifest.Spans, output, ct);
        if (sha256 != manifest.Sha256 || length != manifest.Length)
            throw new InvalidDataException("Invalid file digest: " + manifest.ManifestId);
    }

    // Streams every span in order. Each slice's records are authenticated against the root held by the manifest and
    // every chunk read is verified. The returned SHA-256 is accumulated over exactly the emitted bytes, which is
    // the whole-file digest; it is never folded together from per-extent digests.
    private (string Sha256, long Length) Replay(RecipeCache? cache, IReadOnlyList<ExtentSpan> spans, Stream output, CancellationToken ct)
    {
        var recipes = cache ?? new RecipeCache(chunks, ct);
        using var sink = new ExtentHashWriter(output);
        long length = 0;
        foreach (var span in spans)
        {
            ct.ThrowIfCancellationRequested();
            chunks.ReplayChunks(recipes.Slice(span), 0, span.Length, sink, ct);
            length = checked(length + span.Length);
        }
        return (sink.Finish(), length);
    }

    private long Read(ExtentManifest manifest, long offset, long count, Stream output, CancellationToken ct)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (offset > manifest.Length || count > manifest.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(count), "Range exceeds the file.");
        if (count == 0) return 0;
        var recipes = new RecipeCache(chunks, ct);
        long start = 0;
        long written = 0;
        foreach (var span in manifest.Spans)
        {
            ct.ThrowIfCancellationRequested();
            long end = start + span.Length;
            long from = Math.Max(offset, start);
            long to = Math.Min(offset + count, end);
            if (to > from)
            {
                chunks.ReplayChunks(recipes.Slice(span), from - start, to - from, output, ct);
                written += to - from;
            }
            start = end;
            if (start >= offset + count) break;
        }
        if (written != count) throw new InvalidDataException("Invalid extent length: " + manifest.ManifestId);
        return written;
    }
}
