using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

public sealed record PageIndexReport(GenerationId Generation, int Pages, int SharedPages, int RewrittenPages, bool Incremental);
public sealed record IndexedChildren(IReadOnlyList<TreeEntry> Entries, string? NextAfter);

public sealed partial class SnapshotStore
{
    // A disposable, two-level fence-key index. Leaves are content addressed, never mutated in place.
    // A fence is the inclusive upper bound of its leaf and records that leaf's row count; the root records
    // the total. Rows are strictly ordered and strictly greater than the previous fence, so null rows,
    // duplicates, shuffled or overlapping rows, a cut leaf and a cut root are all rejected before use.
    // Any bad or stale root or leaf falls back to the authoritative v2 replay.
    private const int LeafCount = 256;
    private const int PageFormat = 2;
    private sealed record Fence(string Last, string Digest, int Count);
    private sealed record PageRoot(int Format, long Count, ManifestStamp[] Proof, Fence[] Pages);
    private string PageArea => PathIn("locks", "pages-v1");
    private string RootFile(GenerationId id) => Path.Combine(PageArea, id.Key + ".root");
    private string LeafFile(string hash) => Path.Combine(PageArea, hash + ".leaf");
    private static int CompareNames(string x, string y)
    {
        int parent = ReFS.PathComparer.Compare(Path.GetDirectoryName(x), Path.GetDirectoryName(y));
        return parent != 0 ? parent : ReFS.PathComparer.Compare(x, y);
    }
    private static int FindLeaf(Fence[] pages, string name)
    {
        int lo = 0, hi = pages.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (CompareNames(pages[mid].Last, name) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
    // Leaves are named by the uppercase hex digests this store writes, so no other name can select a leaf.
    private static bool IsGenerationId(GenerationId id) =>
        id.Value is { Length: 32 } value && Guid.TryParseExact(value, "N", out var parsed) && parsed.ToString("N") == value;
    private static bool IsCanonicalPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return ReFS.CheckedRelative(path) == path; }
        catch (ArgumentException) { return false; }
    }
    private static void ValidateFence(Fence? fence)
    {
        if (fence == null || !ReFS.IsDigest(fence.Digest) || !IsCanonicalPath(fence.Last) || fence.Count is < 1 or > LeafCount)
            throw new InvalidDataException("Invalid index fence.");
    }
    private static bool ValidProof(ManifestStamp[]? proof, GenerationId id)
    {
        if (proof is not { Length: > 0 } || proof[0].Id != id) return false;
        foreach (var stamp in proof)
            if (!IsGenerationId(stamp.Id) || stamp.Digest is not { Length: 32 }) return false;
        return true;
    }
    private static byte[] PageBytes(string file, string? digest)
    {
        ReFS.NoLinks(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid page length.");
        if (digest == null)
        {
            // A root carries the digest of its own body as a prefix, so no truncated body can be hashed.
            if (stream.Length <= 32) throw new InvalidDataException("Truncated page.");
            Span<byte> hash = stackalloc byte[32];
            stream.ReadExactly(hash);
            digest = Convert.ToHexString(hash);
        }
        var bytes = new byte[stream.Length - stream.Position];
        stream.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != digest) throw new InvalidDataException("Damaged page.");
        return bytes;
    }
    private PageRoot? TryRoot(GenerationId id, CancellationToken ct)
    {
        string file = RootFile(id);
        if (!File.Exists(file)) return null;
        var root = JsonSerializer.Deserialize<PageRoot>(PageBytes(file, null));
        // A root that cannot be verified against the current manifests is stale or foreign, never reusable.
        if (root == null || root.Format != PageFormat || root.Pages is not { Length: > 0 } || !ValidProof(root.Proof, id))
            return null;
        long count = 0;
        string? last = null;
        foreach (var fence in root.Pages)
        {
            ValidateFence(fence);
            if (last != null && CompareNames(last, fence.Last) >= 0) throw new InvalidDataException("Unordered index fence.");
            last = fence.Last;
            count += fence.Count;
        }
        if (count != root.Count) throw new InvalidDataException("Truncated page index.");
        return Matches(root.Proof, ct) ? root : null;
    }
    // The caller passes the previous fence, so a leaf owns exactly the range (before, Last]. Strict ordering
    // rejects duplicated, shuffled and overlapping rows; the recorded count rejects a cut leaf whose fence was
    // rewritten to match its remaining rows. Validation runs before any row is handed to a reader.
    private Item[] ReadLeaf(Fence fence, string? before)
    {
        ValidateFence(fence);
        var rows = JsonSerializer.Deserialize<Item[]>(PageBytes(LeafFile(fence.Digest), fence.Digest));
        if (rows is not { Length: > 0 } || rows.Length != fence.Count) throw new InvalidDataException("Bad leaf.");
        string? previous = before;
        foreach (var row in rows)
        {
            if (row?.Entry is null) throw new InvalidDataException("Bad leaf row.");
            ValidateItem(row);
            TreeManifest.ValidateMetadata(row.Entry, hashContents: true);
            if (previous != null && CompareNames(previous, row.Path) >= 0) throw new InvalidDataException("Unordered leaf.");
            previous = row.Path;
        }
        if (rows[^1].Path != fence.Last) throw new InvalidDataException("Truncated leaf.");
        return rows;
    }
    private static bool PageMiss(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or ArgumentException;

    /// <summary>Build an optional index over the verified generation. If the direct storage parent has an
    /// index, only touched leaves are decoded and replaced. Fork identity vectors require a full rebuild.</summary>
    public PageIndexReport BuildPageIndex(GenerationId generation, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        ReFS.PrivateDirectory(PageArea);
        var proof = new List<ManifestStamp>();
        var tip = ReadManifest(generation, false, out _, proof);
        // The manifest is authoritative input, so a malformed update fails the build here instead of being
        // mistaken for a damaged cache and replayed a second way.
        var changes = new List<(string Name, Item? Item)>(tip.Updates.Length + tip.Removed.Length);
        foreach (string removed in tip.Removed) changes.Add((ReFS.CheckedRelative(removed), null));
        foreach (var item in tip.Updates)
        {
            ValidateItem(item);
            TreeManifest.ValidateMetadata(item.Entry, hashContents: true);
            changes.Add((item.Path, item));
        }
        PageRoot? parent = null;
        if (tip.StorageParent is { } prior && tip.Fork == null)
        {
            try { parent = TryRoot(prior, ct); }
            catch (Exception e) when (PageMiss(e)) { parent = null; }
        }
        var pages = new List<Fence>();
        int shared = 0;
        if (parent != null)
        {
            Dictionary<int, Item[]>? replacements = null;
            try
            {
                var groups = new Dictionary<int, Dictionary<string, Item?>>();
                foreach (var (name, item) in changes)
                {
                    ct.ThrowIfCancellationRequested();
                    int bucket = Math.Min(FindLeaf(parent.Pages, name), parent.Pages.Length - 1);
                    if (!groups.TryGetValue(bucket, out var delta)) groups[bucket] = delta = new(ReFS.PathComparer);
                    delta[name] = item;
                }
                // Decode and validate every touched leaf before writing a replacement, so a damaged parent
                // leaf falls back to a full replay without leaving a half-updated set of new leaves behind.
                replacements = new(groups.Count);
                foreach (int bucket in groups.Keys)
                {
                    ct.ThrowIfCancellationRequested();
                    var map = ReadLeaf(parent.Pages[bucket], bucket == 0 ? null : parent.Pages[bucket - 1].Last)
                        .ToDictionary(x => x.Path, ReFS.PathComparer);
                    foreach (var (name, item) in groups[bucket])
                        if (item == null) map.Remove(name); else map[name] = item;
                    replacements[bucket] = [.. map.Values];
                }
            }
            catch (Exception e) when (PageMiss(e)) { parent = null; }
            if (parent != null)
            {
                for (int i = 0; i < parent.Pages.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!replacements!.TryGetValue(i, out var rows)) { pages.Add(parent.Pages[i]); shared++; continue; }
                    SaveLeaves(rows);
                }
                proof.AddRange(parent.Proof);
            }
        }
        if (parent == null)
        {
            shared = 0;
            SaveLeaves(ReplayIndex(tip, proof).Items.Values);
        }
        long count = 0;
        foreach (var page in pages) count += page.Count;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PageRoot(PageFormat, count, [.. proof], [.. pages]));
        ct.ThrowIfCancellationRequested();
        AtomicFiles.Write(RootFile(generation), stream => { stream.Write(SHA256.HashData(bytes)); stream.Write(bytes); });
        return new(generation, pages.Count, shared, pages.Count - shared, parent != null);

        void SaveLeaves(IEnumerable<Item> values)
        {
            foreach (var leaf in values.OrderBy(x => x.Path, Comparer<string>.Create(CompareNames)).Chunk(LeafCount))
            {
                ct.ThrowIfCancellationRequested();
                var payload = JsonSerializer.SerializeToUtf8Bytes(leaf);
                string digest = Convert.ToHexString(SHA256.HashData(payload));
                AtomicFiles.Write(LeafFile(digest), file => file.Write(payload));
                pages.Add(new(leaf[^1].Path, digest, leaf.Length));
            }
        }
    }

    private Item? ReadOne(GenerationId id, string path, CancellationToken ct)
    {
        if (Options.UsePageIndex)
        {
            try
            {
                if (TryRoot(id, ct) is { } root)
                {
                    int bucket = FindLeaf(root.Pages, path);
                    // A path past the last fence is only absent when the index covers the whole namespace,
                    // which the root alone cannot prove because its tail may have been rewritten. The
                    // authoritative replay answers those lookups instead of a silent null.
                    if (bucket < root.Pages.Length)
                        return ReadLeaf(root.Pages[bucket], bucket == 0 ? null : root.Pages[bucket - 1].Last)
                            .FirstOrDefault(i => ReFS.PathComparer.Equals(i.Path, path));
                }
            }
            catch (Exception e) when (PageMiss(e)) { }
        }
        return ReadSnapshot(id, ct).Items.Get(path);
    }

    /// <summary>List direct children in platform name order. Pass the last returned relative path for the next page.</summary>
    public IndexedChildren ReadDirectoryPage(GenerationId generation, string directory = "", string? after = null,
        int count = 256, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 65536);
        using var access = Enter(ct);
        if (directory != "")
        {
            directory = ReFS.CheckedRelative(directory);
            if (ReadOne(generation, directory, ct)?.Entry.Kind != EntryKind.Directory) throw new DirectoryNotFoundException(directory);
        }
        if (after != null)
        {
            after = ReFS.CheckedRelative(after);
            if (!ReFS.PathComparer.Equals(Path.GetDirectoryName(after), directory))
                throw new ArgumentException("The cursor is not a child of this directory.", nameof(after));
        }
        var rows = new List<TreeEntry>();
        try
        {
            if (TryRoot(generation, ct) is { } root)
            {
                int start = FindLeaf(root.Pages, after ?? Path.Combine(directory, "\u0001"));
                for (int i = start; i < root.Pages.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var row in ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last))
                    {
                        int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                        if (c > 0) return Finish();
                        if (c == 0 && ReFS.PathComparer.Compare(row.Path, after) > 0) rows.Add(row.Entry);
                        if (rows.Count > count) return Finish();
                    }
                }
                return Finish();
            }
        }
        catch (Exception e) when (PageMiss(e)) { rows.Clear(); }
        rows.AddRange(ReadSnapshot(generation, ct).Items.Values.Where(x => ReFS.PathComparer.Equals(Path.GetDirectoryName(x.Path), directory)
            && ReFS.PathComparer.Compare(x.Path, after) > 0).OrderBy(x => x.Path, ReFS.PathComparer).Take(count + 1).Select(x => x.Entry));
        return Finish();

        IndexedChildren Finish()
        {
            bool more = rows.Count > count;
            if (more) rows.RemoveAt(count);
            return new(rows.AsReadOnly(), more ? rows[^1].RelativePath : null);
        }
    }

    /// <summary>Discard all index generations and shared leaves without affecting the store.</summary>
    public void DropPageIndexes(CancellationToken ct = default)
    {
        using var access = Enter(ct, exclusive: true);
        if (!Directory.Exists(PageArea)) return;
        ReFS.NoLinks(PageArea);
        ReFS.DeleteDirectory(PageArea, Options.CloneOptions.MaxParallelism, ct);
    }
}
