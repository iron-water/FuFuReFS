using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuReFS.Store;

public sealed record PageIndexReport(GenerationId Generation, int Pages, int SharedPages, int RewrittenPages, bool Incremental);
public sealed record IndexedChildren(IReadOnlyList<TreeEntry> Entries, string? NextAfter);

public sealed partial class SnapshotStore
{
    // A disposable, two-level fence-key index. Leaves are content addressed, never mutated in place.
    // A fence is the inclusive upper bound of its leaf and records that leaf's row count; the root records
    // the total. Rows are strictly ordered and strictly greater than the previous fence, so null rows,
    // duplicates, shuffled or overlapping rows, a cut leaf and a cut root are all rejected before use.
    // Format 2 uses JSON (preserved for backward compatibility and small fixtures); format 3 uses a compact
    // prefix-compressed binary encoding for larger trees. Any bad or stale root or leaf falls back to v2 replay.
    private const int LeafCount = 256;
    private const int PageFormat = 2;
    private const int BinaryPageFormat = 3;
    internal const int BinaryPageThreshold = 1024;
    private sealed record Fence(string Last, string Digest, int Count);
    private sealed record PageRoot(int Format, long Count, ManifestStamp[] Proof, Fence[] Pages)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TreeHash { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DirsDigest { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? FileCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? LogicalBytes { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Depth { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PolicyVersion { get; init; }
    }
    private string PageArea => PathIn("locks", "pages-v1");
    private string RootFile(GenerationId id) => Path.Combine(PageArea, id.Key + ".root");
    private string LeafFile(string hash) => Path.Combine(PageArea, hash + ".leaf");
    private string DirsFile(string hash) => Path.Combine(PageArea, hash + ".dirs");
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
    private static int FindParentStart(Fence[] pages, string parent)
    {
        int lo = 0, hi = pages.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ReFS.PathComparer.Compare(Path.GetDirectoryName(pages[mid].Last), parent) < 0) lo = mid + 1;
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
        var body = PageBytes(file, null);
        var root = PagedIndexBinary.IsBinaryRoot(body)
            ? PagedIndexBinary.DecodeRoot(body)
            : JsonSerializer.Deserialize<PageRoot>(body);
        // A root that cannot be verified against the current manifests is stale or foreign, never reusable.
        if (root == null || root.Format is not (PageFormat or BinaryPageFormat) || root.Pages is not { Length: > 0 } ||
            !ValidProof(root.Proof, id))
            return null;
        if (root.TreeHash != null && !ReFS.IsDigest(root.TreeHash)) throw new InvalidDataException("Invalid page tree hash.");
        if (root.DirsDigest != null && !ReFS.IsDigest(root.DirsDigest)) throw new InvalidDataException("Invalid page dir-hashes digest.");
        if (root.FileCount is < 0 || root.LogicalBytes is < 0 || root.Depth is < 0)
            throw new InvalidDataException("Invalid page metadata.");
        long count = 0;
        string? last = null;
        foreach (var fence in root.Pages)
        {
            ValidateFence(fence);
            if (last != null && CompareNames(last, fence.Last) >= 0) throw new InvalidDataException("Unordered index fence.");
            last = fence.Last;
            count += fence.Count;
        }
        if (count != root.Count || root.FileCount > root.Count) throw new InvalidDataException("Truncated page index.");
        return Matches(root.Proof, ct) ? root : null;
    }
    // The caller passes the previous fence, so a leaf owns exactly the range (before, Last]. Strict ordering
    // rejects duplicated, shuffled and overlapping rows; the recorded count rejects a cut leaf whose fence was
    // rewritten to match its remaining rows. Validation runs before any row is handed to a reader.
    private Item[] ReadLeaf(Fence fence, string? before)
    {
        ValidateFence(fence);
        var body = PageBytes(LeafFile(fence.Digest), fence.Digest);
        var rows = PagedIndexBinary.IsBinaryLeaf(body)
            ? PagedIndexBinary.DecodeLeaf(body)
            : JsonSerializer.Deserialize<Item[]>(body);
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
    private Dictionary<string, byte[]> ReadDirHashes(string digest)
    {
        if (!ReFS.IsDigest(digest)) throw new InvalidDataException("Invalid dir-hashes digest.");
        return PagedIndexBinary.DecodeDirHashes(PageBytes(DirsFile(digest), digest));
    }
    private string SaveDirHashes(Dictionary<string, byte[]> hashes)
    {
        var payload = PagedIndexBinary.EncodeDirHashes(hashes);
        string digest = Convert.ToHexString(SHA256.HashData(payload));
        AtomicFiles.Write(DirsFile(digest), file => file.Write(payload));
        return digest;
    }
    private static bool PageMiss(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or ArgumentException;

    /// <summary>Build an optional index over the verified generation. If the direct storage parent has an
    /// index, only touched leaves are decoded and replaced. Fork identity vectors require a full rebuild.</summary>
    public PageIndexReport BuildPageIndex(GenerationId generation, CancellationToken ct = default) =>
        BuildPageIndex(generation, binary: null, ct);

    internal PageIndexReport BuildPageIndex(GenerationId generation, bool? binary, CancellationToken ct = default)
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
            try
            {
                var candidate = TryRoot(prior, ct);
                if (candidate != null && (binary == null || binary.Value == (candidate.Format == BinaryPageFormat)))
                    parent = candidate;
            }
            catch (Exception e) when (PageMiss(e)) { parent = null; }
        }
        var pages = new List<Fence>();
        int shared = 0;
        bool useBinary = false;
        string? treeHash = null;
        string? dirsDigest = null;
        long? fileCount = null;
        long? logicalBytes = null;
        if (parent != null)
        {
            Dictionary<int, Item[]>? replacements = null;
            Dictionary<string, byte[]>? dirHashes = null;
            var dirtyDirs = new HashSet<string>(ReFS.PathComparer);
            var removedDirs = new HashSet<string>(ReFS.PathComparer);
            long fileDelta = 0, byteDelta = 0;
            try
            {
                useBinary = parent.Format == BinaryPageFormat;
                if (parent.DirsDigest != null) dirHashes = ReadDirHashes(parent.DirsDigest);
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
                    {
                        map.TryGetValue(name, out var prev);
                        if (prev?.Entry.Kind == EntryKind.File) { fileDelta--; byteDelta -= prev.Entry.Length; }
                        if (item?.Entry.Kind == EntryKind.File) { fileDelta++; byteDelta += item.Entry.Length; }
                        if (dirHashes != null)
                        {
                            if (prev?.Entry.Kind == EntryKind.Directory && item?.Entry.Kind != EntryKind.Directory)
                                removedDirs.Add(name);
                            if (item?.Entry.Kind == EntryKind.Directory)
                            {
                                removedDirs.Remove(name);
                                dirtyDirs.Add(name);
                            }
                            for (string? p = Path.GetDirectoryName(name); p != null; p = p.Length == 0 ? null : Path.GetDirectoryName(p))
                                dirtyDirs.Add(p);
                        }
                        if (item == null) map.Remove(name); else map[name] = item;
                    }
                    replacements[bucket] = [.. map.Values];
                }
            }
            catch (Exception e) when (PageMiss(e)) { parent = null; }
            if (parent != null)
            {
                var writtenLeaves = new Dictionary<string, Item[]>(StringComparer.Ordinal);
                for (int i = 0; i < parent.Pages.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!replacements!.TryGetValue(i, out var rows)) { pages.Add(parent.Pages[i]); shared++; continue; }
                    SaveLeaves(rows, useBinary, writtenLeaves);
                }
                proof.AddRange(parent.Proof);
                if (parent.FileCount.HasValue && parent.LogicalBytes.HasValue)
                {
                    fileCount = parent.FileCount.Value + fileDelta;
                    logicalBytes = parent.LogicalBytes.Value + byteDelta;
                }
                if (dirHashes != null)
                {
                    try
                    {
                        foreach (string gone in removedDirs) dirHashes.Remove(gone);
                        var fenceArray = pages.ToArray();
                        foreach (string dir in dirtyDirs.OrderDescending(StringComparer.Ordinal))
                        {
                            if (removedDirs.Contains(dir)) continue;
                            ct.ThrowIfCancellationRequested();
                            var kids = CollectDirectChildren(fenceArray, dir, writtenLeaves, ct);
                            kids.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
                            dirHashes[dir] = TreeManifest.HashDirectory(kids, child => dirHashes[child]);
                        }
                        if (dirHashes.TryGetValue("", out var rootBytes))
                        {
                            treeHash = Convert.ToHexString(rootBytes);
                            dirsDigest = SaveDirHashes(dirHashes);
                        }
                    }
                    catch (Exception e) when (PageMiss(e) || e is KeyNotFoundException)
                    {
                        // Damaged or stale sidecar falls back cleanly without breaking incremental leaf reuse.
                        treeHash = null;
                        dirsDigest = null;
                    }
                }
            }
        }
        if (parent == null)
        {
            shared = 0;
            pages.Clear();
            var index = ReplayIndex(tip, proof);
            var tree = index.Tree();
            useBinary = binary ?? (index.Items.Count >= BinaryPageThreshold);
            SaveLeaves(index.Items.Values, useBinary, null);
            fileCount = tree.FileCount;
            logicalBytes = tree.LogicalBytes;
            treeHash = tree.RootHash;
            dirsDigest = SaveDirHashes(tree.DirectoryHashes);
        }
        long count = 0;
        foreach (var page in pages) count += page.Count;
        var root = new PageRoot(useBinary ? BinaryPageFormat : PageFormat, count, [.. proof], [.. pages])
        {
            TreeHash = treeHash,
            DirsDigest = dirsDigest,
            FileCount = fileCount,
            LogicalBytes = logicalBytes,
            Depth = tip.Depth,
            PolicyVersion = tip.PolicyVersion
        };
        var bytes = useBinary ? PagedIndexBinary.EncodeRoot(root) : JsonSerializer.SerializeToUtf8Bytes(root);
        ct.ThrowIfCancellationRequested();
        AtomicFiles.Write(RootFile(generation), stream => { stream.Write(SHA256.HashData(bytes)); stream.Write(bytes); });
        return new(generation, pages.Count, shared, pages.Count - shared, parent != null);

        void SaveLeaves(IEnumerable<Item> values, bool encodeBinary, Dictionary<string, Item[]>? cache)
        {
            foreach (var leaf in values.OrderBy(x => x.Path, Comparer<string>.Create(CompareNames)).Chunk(LeafCount))
            {
                ct.ThrowIfCancellationRequested();
                var payload = encodeBinary ? PagedIndexBinary.EncodeLeaf(leaf) : JsonSerializer.SerializeToUtf8Bytes(leaf);
                string digest = Convert.ToHexString(SHA256.HashData(payload));
                AtomicFiles.Write(LeafFile(digest), file => file.Write(payload));
                pages.Add(new(leaf[^1].Path, digest, leaf.Length));
                cache?.TryAdd(digest, leaf);
            }
        }
    }

    private List<TreeEntry> CollectDirectChildren(Fence[] pages, string directory, Dictionary<string, Item[]>? cache, CancellationToken ct)
    {
        var list = new List<TreeEntry>();
        int start = FindParentStart(pages, directory);
        for (int i = start; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = cache != null && cache.TryGetValue(pages[i].Digest, out var cached)
                ? cached
                : ReadLeaf(pages[i], i == 0 ? null : pages[i - 1].Last);
            foreach (var row in rows)
            {
                int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), directory);
                if (c > 0) return list;
                if (c == 0) list.Add(row.Entry);
            }
        }
        return list;
    }

    private bool TryReadOneFromRoot(PageRoot root, string path, out Item? item, Dictionary<int, Item[]>? leafCache = null)
    {
        int bucket = FindLeaf(root.Pages, path);
        // A path past the last fence is only absent when the index covers the whole namespace,
        // which the root alone cannot prove because its tail may have been rewritten.
        if (bucket >= root.Pages.Length) { item = null; return false; }
        if (leafCache == null || !leafCache.TryGetValue(bucket, out var rows))
        {
            rows = ReadLeaf(root.Pages[bucket], bucket == 0 ? null : root.Pages[bucket - 1].Last);
            leafCache?.Add(bucket, rows);
        }
        int lo = 0, hi = rows.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = CompareNames(rows[mid].Path, path);
            if (cmp == 0) { item = rows[mid]; return true; }
            if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        item = null;
        return true;
    }

    private Item? ReadOne(GenerationId id, string path, CancellationToken ct)
    {
        if (Options.UsePageIndex)
        {
            try
            {
                if (TryRoot(id, ct) is { } root && TryReadOneFromRoot(root, path, out var found))
                    return found;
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

    // --- Fast LogicalWorkspace & ChangePlan hooks backed by verified PageRoot/Leafs ---

    internal bool TryValidateIndexedGeneration(GenerationId id, CancellationToken ct)
    {
        if (!Options.UsePageIndex) return false;
        EnsureAvailable(id);
        try { return TryRoot(id, ct) != null; }
        catch (Exception e) when (PageMiss(e)) { return false; }
    }

    internal WorkspaceQuerySnapshot? TryPagedSnapshot(GenerationId id, string branch, CancellationToken ct)
    {
        if (!Options.UsePageIndex) return null;
        using var access = Enter(ct);
        EnsureAvailable(id);
        try
        {
            if (TryRoot(id, ct) is { TreeHash: { } hash })
                return new(id, branch, WorkspaceQuerySource.Logical, hash, true);
        }
        catch (Exception e) when (PageMiss(e)) { }
        return null;
    }

    internal sealed class PagedFileLease : IDisposable
    {
        private readonly FileStream access;
        internal WorkspaceQuerySnapshot Snapshot { get; }
        internal TreeEntry Entry { get; }
        internal FileStream Stream { get; }

        internal PagedFileLease(FileStream access, WorkspaceQuerySnapshot snapshot, TreeEntry entry, FileStream stream) =>
            (this.access, Snapshot, Entry, Stream) = (access, snapshot, entry, stream);

        public void Dispose()
        {
            try { Stream.Dispose(); }
            finally { access.Dispose(); }
        }
    }

    // Resolves a single regular file through the verified page index, enforcing the exact same snapshot pin,
    // no-link ancestor checks and immutable payload checks as QueryReads. Returns null only on a page miss.
    internal PagedFileLease? TryPagedOpenFile(GenerationId id, string branch, string path, WorkspaceQuerySnapshot? pinned,
        string? cursorKind, Func<TreeEntry, bool> shouldOpenStream, CancellationToken ct,
        out WorkspaceQuerySnapshot? resolvedSnapshot, out TreeEntry? resolvedEntry)
    {
        resolvedSnapshot = null;
        resolvedEntry = null;
        if (!Options.UsePageIndex) return null;
        string relative = ReFS.CheckedRelative(path);
        var access = Enter(ct);
        bool transfer = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            EnsureAvailable(id);
            PageRoot? root;
            Item? item = null;
            bool ancestorsOk = true;
            try
            {
                root = TryRoot(id, ct);
                if (root?.TreeHash == null) return null;
                var leafCache = new Dictionary<int, Item[]>();
                if (!TryReadOneFromRoot(root, relative, out item, leafCache)) return null;
                if (item?.Entry.Kind == EntryKind.File)
                {
                    for (string? parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    {
                        if (!TryReadOneFromRoot(root, parent, out var ancestor, leafCache)) return null;
                        if (ancestor?.Entry.Kind != EntryKind.Directory) { ancestorsOk = false; break; }
                    }
                }
            }
            catch (Exception e) when (PageMiss(e)) { return null; }

            var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
            if (pinned != null && pinned != snapshot)
                throw new InvalidOperationException($"The {cursorKind} cursor belongs to another observation: " +
                    $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                    $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
            if (item == null) throw new FileNotFoundException("No such file.", path);
            if (item.Entry.Kind != EntryKind.File)
            {
                if (item.Entry.Kind != EntryKind.Directory) throw new InvalidOperationException("Refusing to follow a link: " + path);
                throw new FileNotFoundException("A regular file was expected.", path);
            }
            if (!ancestorsOk) throw new InvalidOperationException("Refusing to read through a link: " + path);
            resolvedSnapshot = snapshot;
            resolvedEntry = item.Entry;
            if (!shouldOpenStream(item.Entry)) return null;
            var stream = OpenOwner(item);
            transfer = true;
            return new(access, snapshot, item.Entry, stream);
        }
        finally { if (!transfer) access.Dispose(); }
    }

    internal bool TryPagedListDirectory(GenerationId id, string directory, CancellationToken ct, out IReadOnlyList<TreeEntry> entries)
    {
        entries = [];
        if (!Options.UsePageIndex) return false;
        string normalized = directory == "" ? "" : ReFS.CheckedRelative(directory);
        using var access = Enter(ct);
        EnsureAvailable(id);
        List<TreeEntry> list;
        bool exists = true;
        try
        {
            var root = TryRoot(id, ct);
            if (root == null) return false;
            if (normalized != "")
            {
                var leafCache = new Dictionary<int, Item[]>();
                if (!TryReadOneFromRoot(root, normalized, out var dirItem, leafCache)) return false;
                if (dirItem?.Entry.Kind != EntryKind.Directory) exists = false;
                else
                {
                    for (string? p = Path.GetDirectoryName(normalized); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    {
                        if (!TryReadOneFromRoot(root, p, out var anc, leafCache)) return false;
                        if (anc?.Entry.Kind != EntryKind.Directory) { exists = false; break; }
                    }
                }
            }
            if (!exists) list = [];
            else list = CollectDirectChildren(root.Pages, normalized, null, ct);
        }
        catch (Exception e) when (PageMiss(e)) { return false; }

        if (!exists) throw new DirectoryNotFoundException(directory);
        list.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        entries = list.ToArray();
        return true;
    }

    internal bool TryPagedListDirectoryPage(GenerationId id, string branch, string directory, int pageSize, string? afterPath,
        WorkspaceQuerySnapshot? pinned, string parameters, CancellationToken ct, out WorkspaceDirectoryPage? page)
    {
        page = null;
        if (!Options.UsePageIndex) return false;
        using var access = Enter(ct);
        EnsureAvailable(id);
        PageRoot? root;
        List<TreeEntry> list;
        bool exists = true;
        try
        {
            root = TryRoot(id, ct);
            if (root?.TreeHash == null) return false;
            if (directory != "")
            {
                var leafCache = new Dictionary<int, Item[]>();
                if (!TryReadOneFromRoot(root, directory, out var dirItem, leafCache)) return false;
                if (dirItem?.Entry.Kind != EntryKind.Directory) exists = false;
                else
                {
                    for (string? p = Path.GetDirectoryName(directory); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    {
                        if (!TryReadOneFromRoot(root, p, out var anc, leafCache)) return false;
                        if (anc?.Entry.Kind != EntryKind.Directory) { exists = false; break; }
                    }
                }
            }
            list = exists ? CollectDirectChildren(root.Pages, directory, null, ct) : [];
        }
        catch (Exception e) when (PageMiss(e)) { return false; }

        var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
        if (pinned != null && pinned != snapshot)
            throw new InvalidOperationException($"The directory cursor belongs to another observation: " +
                $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
        if (!exists) throw new DirectoryNotFoundException(directory.Length == 0 ? "/" : directory);
        var ordered = list.ToArray();
        Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        int start = 0;
        if (afterPath != null)
        {
            start = Array.FindIndex(ordered, entry => string.Equals(entry.RelativePath, afterPath, StringComparison.Ordinal)) + 1;
            if (start == 0) throw new InvalidOperationException("The directory cursor no longer names a listed entry: " + afterPath);
        }
        int take = Math.Min(pageSize, ordered.Length - start);
        TreeEntry[] entries = take > 0 ? ordered[start..(start + take)] : [];
        WorkspaceDirectoryCursor? next = start + take < ordered.Length
            ? new WorkspaceDirectoryCursor(snapshot, parameters, directory, pageSize, entries[^1].RelativePath) : null;
        page = new(directory, snapshot, entries, ordered.Length, next);
        return true;
    }

    private bool TryCollectGlobMatches(PageRoot root, IReadOnlyList<string> include, Func<TreeEntry, bool> predicate,
        CancellationToken ct, out List<TreeEntry> matches)
    {
        var found = new List<TreeEntry>();
        matches = found;
        var leafCache = new Dictionary<int, Item[]>();
        var seenPaths = new HashSet<string>(ReFS.PathComparer);
        bool fullScan = false;
        var scopes = new List<(string Prefix, bool DirectOnly)>();
        foreach (string raw in include)
        {
            var trimmed = raw.Length > 1 && (raw[^1] is '/' or '\\') ? raw[..^1] : raw;
            var segments = trimmed.Split(['/', '\\']);
            int lit = 0;
            while (lit < segments.Length && segments[lit] != "**" && segments[lit].AsSpan().IndexOfAny('*', '?') < 0) lit++;
            if (lit == 0) { fullScan = true; break; }
            string prefix = string.Join(Path.DirectorySeparatorChar, segments, 0, lit);
            bool directOnly = lit == segments.Length - 1 && segments[^1] != "**";
            scopes.Add((prefix, directOnly));
        }

        if (fullScan)
        {
            for (int i = 0; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var row in ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last))
                    if (predicate(row.Entry)) found.Add(row.Entry);
            }
            return true;
        }

        void Consider(TreeEntry entry)
        {
            if (seenPaths.Add(entry.RelativePath) && predicate(entry)) found.Add(entry);
        }

        foreach (var (prefix, directOnly) in scopes)
        {
            ct.ThrowIfCancellationRequested();
            // Check prefix itself and every ancestor directory (directories pass PathSelection when a descendant can match).
            for (string? anc = prefix; !string.IsNullOrEmpty(anc); anc = Path.GetDirectoryName(anc))
            {
                if (!TryReadOneFromRoot(root, anc, out var ancItem, leafCache)) return false;
                if (ancItem != null) Consider(ancItem.Entry);
            }
            // Scan direct children (parent == prefix) and, when not directOnly, descendants (parent starts with prefix + sep).
            ScanParentPrefix(prefix, subtree: !directOnly);
        }
        return true;

        void ScanParentPrefix(string dir, bool subtree)
        {
            int start = FindParentStart(root.Pages, dir);
            for (int i = start; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!leafCache.TryGetValue(i, out var rows))
                    leafCache[i] = rows = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last);
                foreach (var row in rows)
                {
                    int c = ReFS.PathComparer.Compare(Path.GetDirectoryName(row.Path), dir);
                    if (c > 0) goto DoneDirect;
                    if (c == 0) Consider(row.Entry);
                }
            }
        DoneDirect:
            if (!subtree) return;
            string subStart = dir + Path.DirectorySeparatorChar;
            string subEnd = dir + (char)(Path.DirectorySeparatorChar + 1);
            int subIdx = FindParentStart(root.Pages, subStart);
            for (int i = subIdx; i < root.Pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!leafCache.TryGetValue(i, out var rows))
                    leafCache[i] = rows = ReadLeaf(root.Pages[i], i == 0 ? null : root.Pages[i - 1].Last);
                foreach (var row in rows)
                {
                    string parent = Path.GetDirectoryName(row.Path)!;
                    if (ReFS.PathComparer.Compare(parent, subEnd) >= 0) return;
                    if (ReFS.PathComparer.Compare(parent, subStart) >= 0) Consider(row.Entry);
                }
            }
        }
    }

    internal bool TryPagedGlob(GenerationId id, string pattern, PathSelection filter, CancellationToken ct, out IReadOnlyList<TreeEntry> matches)
    {
        matches = [];
        if (!Options.UsePageIndex) return false;
        using var access = Enter(ct);
        EnsureAvailable(id);
        try
        {
            var root = TryRoot(id, ct);
            if (root == null) return false;
            if (!TryCollectGlobMatches(root, [pattern], e => e.Kind == EntryKind.File && filter.Allows(e.RelativePath, false), ct, out var list))
                return false;
            list.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            matches = list;
            return true;
        }
        catch (Exception e) when (PageMiss(e)) { return false; }
    }

    internal bool TryPagedGlobPage(GenerationId id, string branch, WorkspaceGlobRequest request, PathSelection filter,
        string? afterPath, WorkspaceQuerySnapshot? pinned, string parameters, Func<TreeEntry, bool> allows,
        CancellationToken ct, out WorkspaceGlobPage? page)
    {
        page = null;
        if (!Options.UsePageIndex) return false;
        using var access = Enter(ct);
        EnsureAvailable(id);
        PageRoot? root;
        List<TreeEntry> matched;
        try
        {
            root = TryRoot(id, ct);
            if (root?.TreeHash == null) return false;
            if (!TryCollectGlobMatches(root, request.Include, allows, ct, out matched)) return false;
        }
        catch (Exception e) when (PageMiss(e)) { return false; }

        var snapshot = new WorkspaceQuerySnapshot(id, branch, WorkspaceQuerySource.Logical, root.TreeHash, true);
        if (pinned != null && pinned != snapshot)
            throw new InvalidOperationException($"The glob cursor belongs to another observation: " +
                $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
                $"{snapshot.Branch} {snapshot.Generation} {snapshot.Source} {snapshot.Stamp}. Restart the query from its first page.");
        matched.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        var entries = new List<TreeEntry>(Math.Min(request.PageSize, matched.Count));
        bool more = false;
        foreach (var entry in matched)
        {
            if (afterPath != null && string.CompareOrdinal(entry.RelativePath, afterPath) <= 0) continue;
            if (entries.Count < request.PageSize) entries.Add(entry);
            else { more = true; break; }
        }
        WorkspaceGlobCursor? next = more ? new WorkspaceGlobCursor(snapshot, parameters, request, entries[^1].RelativePath) : null;
        page = new(snapshot, entries, matched.Count, next);
        return true;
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
