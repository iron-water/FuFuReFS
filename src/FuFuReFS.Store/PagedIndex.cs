using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

public sealed record PageIndexReport(GenerationId Generation, int Pages, int SharedPages, int RewrittenPages, bool Incremental);
public sealed record IndexedChildren(IReadOnlyList<TreeEntry> Entries, string? NextAfter);

public sealed partial class SnapshotStore
{
    // A disposable, two-level fence-key index. Leaves are content addressed, never mutated in place.
    // A bad leaf, a new manifest digest (including a cut) or a missing cache always falls back to v2.
    private const int LeafCount = 256;
    private sealed record Fence(string Last, string Digest);
    private sealed record PageRoot(ManifestStamp[] Proof, Fence[] Pages);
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
    private static byte[] PageBytes(string file, string? digest)
    {
        ReFS.NoLinks(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < 1 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid page length.");
        if (digest == null)
        {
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
        if (root?.Proof is not { Length: > 0 } || root.Proof[0].Id != id || root.Pages == null || !Matches(root.Proof, ct)) return null;
        string? last = null;
        foreach (var fence in root.Pages)
        {
            if (fence?.Digest is not { Length: 64 } || !fence.Digest.All(char.IsAsciiHexDigit) ||
                string.IsNullOrEmpty(fence.Last) || last != null && CompareNames(last, fence.Last) >= 0)
                throw new InvalidDataException("Invalid index fence.");
            last = fence.Last;
        }
        return root;
    }
    private Item[] ReadLeaf(Fence fence)
    {
        var rows = JsonSerializer.Deserialize<Item[]>(PageBytes(LeafFile(fence.Digest), fence.Digest));
        if (rows is not { Length: > 0 and <= LeafCount } || rows[^1].Path != fence.Last) throw new InvalidDataException("Bad leaf.");
        foreach (var row in rows) ValidateItem(row);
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
        PageRoot? parent = null;
        if (tip.StorageParent is { } prior && tip.Fork == null)
        {
            try { parent = TryRoot(prior, ct); }
            catch (Exception e) when (PageMiss(e)) { }
        }
        var pages = new List<Fence>();
        int shared = 0;
        if (parent?.Pages.Length > 0)
        {
            try
            {
                var groups = new Dictionary<int, Dictionary<string, Item?>>();
                void Change(string name, Item? item)
                {
                    ct.ThrowIfCancellationRequested();
                    int bucket = Math.Min(FindLeaf(parent.Pages, name), parent.Pages.Length - 1);
                    if (!groups.TryGetValue(bucket, out var delta)) groups[bucket] = delta = new(ReFS.PathComparer);
                    delta[name] = item;
                }
                foreach (var name in tip.Removed) Change(ReFS.CheckedRelative(name), null);
                foreach (var item in tip.Updates) { ValidateItem(item); Change(item.Path, item); }
                for (int i = 0; i < parent.Pages.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!groups.TryGetValue(i, out var delta)) { pages.Add(parent.Pages[i]); shared++; continue; }
                    var map = ReadLeaf(parent.Pages[i]).ToDictionary(x => x.Path, ReFS.PathComparer);
                    foreach (var (name, item) in delta)
                        if (item == null) map.Remove(name); else map[name] = item;
                    SaveLeaves(map.Values);
                }
                proof.AddRange(parent.Proof);
            }
            catch (Exception e) when (PageMiss(e)) { parent = null; }
        }
        else parent = null;
        if (parent == null)
        {
            shared = 0;
            pages.Clear();
            SaveLeaves(ReplayIndex(tip, proof).Items.Values);
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PageRoot([.. proof], [.. pages]));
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
                pages.Add(new(leaf[^1].Path, digest));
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
                    return bucket == root.Pages.Length ? null : ReadLeaf(root.Pages[bucket]).FirstOrDefault(i => ReFS.PathComparer.Equals(i.Path, path));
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
                    foreach (var row in ReadLeaf(root.Pages[i]))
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
