using System.Security.Cryptography;

namespace FuFuReFS.Store;

/// <summary>How one observed generation differs from the next older state along the same path lineage.</summary>
public enum FileChangeKind
{
    /// <summary>The entry is identical to the older observed state, or the path is absent in both.</summary>
    Unchanged = 0,
    /// <summary>The path holds an entry here and held none in the older observed state.</summary>
    Created = 1,
    /// <summary>The entry differs in content, metadata, attributes or policy from the older observed state.</summary>
    Modified = 2,
    /// <summary>The path held an entry in the older observed state and is absent here.</summary>
    Deleted = 3,
    /// <summary>The older state cannot be observed (the history was cut or an ancestor manifest is gone),
    /// so whether this generation changed the path is unproven.</summary>
    Unverified = 4
}

/// <summary>Why an ancestry walk stopped. Bounds and missing history are reported, never hidden.</summary>
public enum HistoryStop
{
    /// <summary>The oldest inspected generation has no logical parents and its history was not cut.</summary>
    Root = 0,
    /// <summary>The oldest inspected generation carries the history-cut marker.</summary>
    Truncated = 1,
    /// <summary>An ancestor manifest is gone, so the link to older history cannot be read.</summary>
    MissingManifest = 2,
    /// <summary>A caller bound stopped the walk; older history may exist.</summary>
    Limit = 3
}

/// <summary>One generation observed while walking the single-path lineage of a branch, newest first.
/// Positions of a merge generation that the lineage did not enter are not listed; query them by their id.</summary>
public sealed record FileVersion
{
    /// <summary>Generation where the recorded entry (or absence) was observed.</summary>
    public required GenerationId Generation { get; init; }
    public required DateTime CreatedUtc { get; init; }
    /// <summary>Storage depth of the generation; zero for every compacted root.</summary>
    public required int Depth { get; init; }
    /// <summary>Logical parents in stored order. Two parents mark a merge generation.</summary>
    public required IReadOnlyList<GenerationId> LogicalParents { get; init; }
    /// <summary>The stored entry, or null when the path is absent in this generation.</summary>
    public TreeEntry? Entry { get; init; }
    /// <summary>Stored hidden/read-only/system/archive flags. Compared as part of <see cref="Change"/>.</summary>
    public FileAttributes? Attributes { get; init; }
    /// <summary>Difference from the next older version observed along the lineage.</summary>
    public required FileChangeKind Change { get; init; }
    /// <summary>Generation that stores the payload bytes, when the path holds a regular file.</summary>
    public GenerationId? Owner { get; init; }
    /// <summary>Owner-relative payload name. It differs from the observed path when a namespace move reused
    /// immutable bytes still stored under their original owner name; that is payload provenance, not a rename map.</summary>
    public string? PayloadPath { get; init; }
    /// <summary>True when the payload file is present in the store right now. An explicit reclamation
    /// marker on the owning generation does not hide a payload that another retained generation still
    /// references; the marker of this record's own generation does block it.</summary>
    public bool ContentReadable { get; init; }
    /// <summary>True when the generation has two logical parents.</summary>
    public bool IsMerge { get; init; }
    /// <summary>Set to the second logical parent when the lineage continued through that parent because the
    /// path state matched it. Always null when only the first parent is followed.</summary>
    public GenerationId? MergeParent { get; init; }
    /// <summary>True when this generation's data was marked reclaimed by garbage collection.</summary>
    public bool DataReclaimed { get; init; }
    /// <summary>True when the generation carries the history-cut marker.</summary>
    public bool HistoryTruncated { get; init; }
    /// <summary>True when older history cannot be proven after this record: the history was cut or an ancestor
    /// manifest is gone. Page and ancestry bounds are reported by the page instead.</summary>
    public bool Boundary { get; init; }
    /// <summary>Audit metadata recorded in this generation's manifest, when the change was committed with
    /// one. Null for a generation that recorded none, including every generation older than the member.</summary>
    public CommitMetadata? Commit { get; init; }
}

/// <summary>Bounds and continuation for one file history page.</summary>
public sealed record FileHistoryOptions
{
    /// <summary>Maximum generations inspected by one call. Must be positive. Default 128.</summary>
    public int MaxGenerations { get; init; } = 128;
    /// <summary>Maximum records returned in the page. Zero means no record bound. Default 64.</summary>
    public int Limit { get; init; } = 64;
    /// <summary>Continue inspecting at this generation, taken from <see cref="FileHistoryPage.Resume"/>.</summary>
    public GenerationId? ContinueFrom { get; init; }
    /// <summary>Also return generations where the path did not change. Default false.</summary>
    public bool IncludeUnchanged { get; init; }
    /// <summary>At a merge generation, continue into the second logical parent when the path state matches it.
    /// Default true. False follows the first logical parent only.</summary>
    public bool FollowMergedParents { get; init; } = true;
}

/// <summary>One bounded page of file history. Newest version first.</summary>
public sealed record FileHistoryPage
{
    public required GenerationId Head { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyList<FileVersion> Versions { get; init; }
    /// <summary>Generation to pass as <see cref="FileHistoryOptions.ContinueFrom"/> for the next page, or null
    /// when the walk reached its end or a proven boundary.</summary>
    public GenerationId? Resume { get; init; }
    public required HistoryStop Stop { get; init; }
    /// <summary>Generations examined by this call, including unchanged ones that the filter dropped and the
    /// resume point when a page bound stopped the walk.</summary>
    public int Inspected { get; init; }
}

/// <summary>One distinct content of a path as proven by stored manifests, anchored at the generation that
/// produced it. Consecutive generations with the same bytes and kind share one record.</summary>
public sealed record FileContentVersion
{
    public required string Sha256 { get; init; }
    public required long Length { get; init; }
    /// <summary>Generation where this content appears (or where an unproven older state leaves it unverified).</summary>
    public required GenerationId Generation { get; init; }
    public required DateTime CreatedUtc { get; init; }
    /// <summary>How this content appeared: created, changed, or unverified at a cut or missing ancestor.</summary>
    public required FileChangeKind Change { get; init; }
    /// <summary>Generation that stores the bytes.</summary>
    public required GenerationId Owner { get; init; }
    /// <summary>Owner-relative payload name, used to resolve the bytes of this content.</summary>
    public required string PayloadPath { get; init; }
    /// <summary>True when the payload file is present right now and the generation carries no reclamation
    /// marker; <see cref="SnapshotStore.OpenFileVersion"/> succeeds exactly when this generation is still
    /// readable. An expired owner generation can still back this retained generation's shared payload.</summary>
    public required bool Readable { get; init; }
    /// <summary>True when the entry is snapshot-only, so change sets cannot modify it.</summary>
    public bool SnapshotOnly { get; init; }
    /// <summary>True when this content's generation was marked reclaimed by garbage collection.</summary>
    public bool DataReclaimed { get; init; }
    /// <summary>Audit metadata recorded in the manifest of <see cref="Generation"/>, or null when it recorded none.</summary>
    public CommitMetadata? Commit { get; init; }
}

/// <summary>Bounds and continuation for one content version page.</summary>
public sealed record FileContentOptions
{
    /// <summary>Maximum generations inspected by one call. Must be positive. Default 128.</summary>
    public int MaxGenerations { get; init; } = 128;
    /// <summary>Maximum content records returned in the page. Zero means no record bound. Default 64.</summary>
    public int Limit { get; init; } = 64;
    /// <summary>Continue inspecting at this generation, taken from <see cref="FileContentPage.Resume"/>.</summary>
    public GenerationId? ContinueFrom { get; init; }
    /// <summary>At a merge generation, continue into the second logical parent when the path state matches it.
    /// Default true.</summary>
    public bool FollowMergedParents { get; init; } = true;
}

/// <summary>One bounded page of content versions. Newest content first.</summary>
public sealed record FileContentPage
{
    public required GenerationId Head { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyList<FileContentVersion> Versions { get; init; }
    /// <summary>Generation to pass as <see cref="FileContentOptions.ContinueFrom"/> for the next page, or null
    /// when the walk ended.</summary>
    public GenerationId? Resume { get; init; }
    public required HistoryStop Stop { get; init; }
    public int Inspected { get; init; }
}

/// <summary>Bounds and continuation for one generation list page.</summary>
public sealed record GenerationListOptions
{
    /// <summary>Maximum generations inspected by one call. Must be positive. Default 128.</summary>
    public int MaxGenerations { get; init; } = 128;
    /// <summary>Maximum generations returned in the page. Zero means no record bound. Default 64.</summary>
    public int Limit { get; init; } = 64;
    /// <summary>Continue inspecting at this generation, taken from <see cref="GenerationListPage.Resume"/>.</summary>
    public GenerationId? ContinueFrom { get; init; }
}

/// <summary>One bounded page of a branch's mainline generations, newest first. A merge row lists both logical
/// parents; the side parent's own history is not flattened into this list.</summary>
public sealed record GenerationListPage
{
    public IReadOnlyList<RevisionInfo> Generations { get; init; } = [];
    /// <summary>Generation to pass as <see cref="GenerationListOptions.ContinueFrom"/> for the next page.</summary>
    public GenerationId? Resume { get; init; }
    public required HistoryStop Stop { get; init; }
    public int Inspected { get; init; }
}

public sealed partial class SnapshotStore
{
    private static bool SameEntry(TreeEntry left, TreeEntry right) => (left with { FileId = null }) == (right with { FileId = null });

    // Matches the store's own notion of a changed item: entry fields without the volume-specific file identity,
    // path policy and the portable attributes.
    private static bool SameState(Item? left, Item? right) => left is null ? right is null : right is not null && left.Same(right);

    // True when the requested generation's version can be served. Same strict rule as EnsureAvailable and
    // OpenRead for the requested generation: a generation carrying a data.reclaimed marker is never served,
    // even while a shared payload file is still on disk. A generation that is not marked reclaimed may
    // reference an expired owner generation's shared payload (generation expiry is not owner expiry), so
    // only the payload itself is checked there: present, link-free, read-only and of the manifest length.
    // Reads no payload bytes and never walks the store graph.
    private bool VersionAvailable(GenerationId generation, Item item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (item.Entry.Kind != EntryKind.File || item.Owner is null) return false;
        if (File.Exists(ExpiredPath(generation))) return false;
        string source = Source(item);
        try
        {
            ReFS.NoLinks(source);
            var attributes = File.GetAttributes(source);
            if (!attributes.HasFlag(FileAttributes.ReadOnly) || attributes.HasFlag(FileAttributes.Directory)) return false;
            using var handle = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return RandomAccess.GetLength(handle) == item.Entry.Length;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Buffers one stored payload into an exact-size buffer and checks it against its manifest. The actual
    // file length must equal the manifest length before anything is allocated, so a damaged or swapped
    // source cannot stream unbounded bytes into memory; the read itself is bounded by that length.
    private byte[] ReadPayloadVerified(Item item)
    {
        if (item.Entry.Kind != EntryKind.File || item.Owner is null)
            throw new InvalidDataException("Not a stored file payload: " + item.Path);
        long length = item.Entry.Length;
        if (length < 0 || length > int.MaxValue)
            throw new NotSupportedException("Payload exceeds the in-memory read limit: " + item.Path);
        string source = Source(item);
        ReFS.NoLinks(source);
        using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1,
            System.IO.FileOptions.SequentialScan);
        if (file.Length != length)
            throw new InvalidDataException("Stored payload length does not match its manifest: " + item.Path);
        var bytes = new byte[(int)length];
        try { file.ReadExactly(bytes); }
        catch (EndOfStreamException e) { throw new InvalidDataException("Stored payload is shorter than its manifest: " + item.Path, e); }
        if (Convert.ToHexString(SHA256.HashData(bytes)) != item.Entry.Sha256)
            throw new InvalidDataException("Stored payload does not match its manifest digest: " + item.Path);
        return bytes;
    }

    // Path-local projection of the store's verified storage replay. It reads every manifest through
    // ReadRevision (checksum and revision validation), applies a delta exactly like ReplayIndex (updates
    // win over removed names, which win over the inherited state) and validates the storage depth chain,
    // so a bounded single-path query costs one manifest read per generation instead of a full namespace
    // rebuild. Logical ancestry is walked explicitly and tolerates retired ancestors.
    private sealed class FileHistoryWalk(SnapshotStore store, string path, CancellationToken ct)
    {
        private readonly Dictionary<GenerationId, Revision> revisions = [];
        private readonly Dictionary<GenerationId, Item?> items = [];
        private readonly HashSet<GenerationId> missing = [];

        /// <summary>Reads one generation and its state for the path. False means the manifest is gone.</summary>
        internal bool TryVisit(GenerationId id, out Revision revision, out Item? item)
        {
            ct.ThrowIfCancellationRequested();
            _ = id.Key;
            if (revisions.TryGetValue(id, out revision!))
            {
                item = ItemOf(revision);
                return true;
            }
            if (missing.Contains(id))
            {
                item = null;
                return false;
            }
            try { revision = store.ReadRevision(id); }
            catch (FileNotFoundException) { missing.Add(id); item = null; return false; }
            catch (DirectoryNotFoundException) { missing.Add(id); item = null; return false; }
            revisions.Add(id, revision);
            item = ItemOf(revision);
            return true;
        }

        internal Revision RevisionOf(GenerationId id) => revisions[id];

        private Item? ItemOf(Revision revision)
        {
            if (items.TryGetValue(revision.Id, out var cached)) return cached;
            var pending = new List<GenerationId>();
            var seen = new HashSet<GenerationId>();
            var current = revision;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (items.TryGetValue(current.Id, out var known)) return Remember(pending, known);
                pending.Add(current.Id);
                if (!seen.Add(current.Id)) throw new InvalidDataException("Broken generation chain.");
                Item? found = FindUpdate(current.Updates, path);
                if (found != null) return Remember(pending, found);
                if (Contains(current.Removed, path)) return Remember(pending, null);
                if (current.StorageParent is not { } parent) return Remember(pending, null);
                current = StorageParent(current, parent);
            }
        }

        private Revision StorageParent(Revision child, GenerationId parent)
        {
            if (!revisions.TryGetValue(parent, out var older))
            {
                if (missing.Contains(parent)) throw new InvalidDataException("Stored delta chain is missing a manifest: " + parent);
                try { older = store.ReadRevision(parent); }
                catch (FileNotFoundException e) { throw new InvalidDataException("Stored delta chain is missing a manifest: " + parent, e); }
                catch (DirectoryNotFoundException e) { throw new InvalidDataException("Stored delta chain is missing a manifest: " + parent, e); }
                revisions[parent] = older;
            }
            if (older.Depth + 1 != child.Depth) throw new InvalidDataException("Broken generation chain.");
            return older;
        }

        private Item? Remember(List<GenerationId> pending, Item? item)
        {
            foreach (var id in pending) items[id] = item;
            return item;
        }

        private static Item? FindUpdate(Item[] updates, string path)
        {
            int low = 0, high = updates.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int order = string.CompareOrdinal(updates[middle].Path, path);
                if (order == 0) return updates[middle];
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            // A binary-search miss is only authoritative for an ordinal-sorted array. A manifest written by
            // an older format may not be sorted, and a Windows lookup ignores case like the store's own
            // dictionaries, so every miss is confirmed by a full pass instead of being reported as absence.
            foreach (var item in updates)
                if (ReFS.PathComparer.Equals(item.Path, path)) return item;
            return null;
        }

        private static bool Contains(string[] removed, string path)
        {
            if (removed.Length == 0) return false;
            if (Array.BinarySearch(removed, path, StringComparer.Ordinal) >= 0) return true;
            // Same reasoning as FindUpdate: never turn an unproven binary-search miss into a removal.
            foreach (string name in removed)
                if (ReFS.PathComparer.Equals(name, path)) return true;
            return false;
        }
    }

    // The lineage predecessor of one generation for a single path. A merge continues into the second
    // logical parent only when the path state there matches this generation and the first parent does not;
    // otherwise the first logical parent is followed. Returns null when the first parent's manifest is gone.
    private static GenerationId? SelectPredecessor(FileHistoryWalk walk, Revision revision, Item? item, bool followMerged,
        out Item? older, out bool throughSecond)
    {
        throughSecond = false;
        older = null;
        var parents = revision.LogicalParents;
        if (!walk.TryVisit(parents[0], out _, out var first)) return null;
        older = first;
        if (parents.Length < 2 || !followMerged || SameState(item, first)) return parents[0];
        if (walk.TryVisit(parents[1], out _, out var second) && SameState(item, second))
        {
            older = second;
            throughSecond = true;
            return parents[1];
        }
        return parents[0];
    }

    private static FileChangeKind ChangeBetween(Item? item, Item? older) =>
        item is null ? older is null ? FileChangeKind.Unchanged : FileChangeKind.Deleted :
        older is null ? FileChangeKind.Created :
        item.Same(older) ? FileChangeKind.Unchanged : FileChangeKind.Modified;

    // Content identity ignores metadata: a touch or an attribute change is not a new content version.
    private static FileChangeKind ContentChange(Item? item, Item? older)
    {
        bool file = item?.Entry.Kind == EntryKind.File;
        bool olderFile = older?.Entry.Kind == EntryKind.File;
        if (!file) return olderFile ? FileChangeKind.Deleted : FileChangeKind.Unchanged;
        if (!olderFile) return FileChangeKind.Created;
        return item!.Entry.Length == older!.Entry.Length && item.Entry.Sha256 == older.Entry.Sha256 &&
            item.Entry.SnapshotOnly == older.Entry.SnapshotOnly ? FileChangeKind.Unchanged : FileChangeKind.Modified;
    }

    private FileVersion Version(Revision revision, Item? item, FileChangeKind change, GenerationId? mergeParent,
        bool boundary, CancellationToken ct)
    {
        bool file = item?.Entry.Kind == EntryKind.File;
        return new FileVersion
        {
            Generation = revision.Id,
            CreatedUtc = revision.CreatedUtc,
            Depth = revision.Depth,
            LogicalParents = Array.AsReadOnly(revision.LogicalParents),
            Entry = item?.Entry,
            Attributes = item?.Attributes,
            Change = change,
            Owner = file ? item!.Owner : null,
            PayloadPath = file ? item!.SourcePath : null,
            ContentReadable = file && VersionAvailable(revision.Id, item!, ct),
            IsMerge = revision.LogicalParents.Length == 2,
            MergeParent = mergeParent,
            DataReclaimed = File.Exists(ExpiredPath(revision.Id)),
            HistoryTruncated = revision.HistoryTruncated,
            Boundary = boundary,
            Commit = revision.Commit
        };
    }

    /// <summary>Versions of one path along a branch head, newest first. The walk holds the store's shared
    /// read lock, so garbage collection cannot retire manifests while it runs.</summary>
    public FileHistoryPage GetFileHistory(string branch, string path, FileHistoryOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var access = Enter(ct);
        return FileHistoryCore(Head(branch), path, options ?? new(), ct);
    }

    /// <summary>Versions of one path along the ancestry of a generation, newest first.</summary>
    public FileHistoryPage GetFileHistory(GenerationId head, string path, FileHistoryOptions? options = null, CancellationToken ct = default)
    {
        _ = head.Key;
        using var access = Enter(ct);
        return FileHistoryCore(head, path, options ?? new(), ct);
    }

    private FileHistoryPage FileHistoryCore(GenerationId head, string path, FileHistoryOptions options, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Limit);
        if (options.ContinueFrom is { } continued) _ = continued.Key;
        string relative = ReFS.CheckedRelative(path);
        var walk = new FileHistoryWalk(this, relative, ct);
        var versions = new List<FileVersion>();
        GenerationId? next = options.ContinueFrom ?? head;
        int inspected = 0;
        var stop = HistoryStop.Limit;
        GenerationId? resume = null;
        while (next is { } current)
        {
            ct.ThrowIfCancellationRequested();
            if (inspected >= options.MaxGenerations)
            {
                stop = HistoryStop.Limit;
                resume = current;
                break;
            }
            if (!walk.TryVisit(current, out var revision, out var item))
            {
                stop = HistoryStop.MissingManifest;
                break;
            }
            inspected++;
            GenerationId? olderId = null;
            GenerationId? mergeParent = null;
            FileChangeKind change;
            HistoryStop? end = null;
            if (revision.HistoryTruncated)
            {
                // The state here is complete, but whether the path changed relative to the lost history is not.
                // An absent path stays an unchanged absence, exactly like an uncut root.
                change = item is null ? FileChangeKind.Unchanged : FileChangeKind.Unverified;
                end = HistoryStop.Truncated;
            }
            else if (revision.LogicalParents.Length == 0)
            {
                change = item is null ? FileChangeKind.Unchanged : FileChangeKind.Created;
                end = HistoryStop.Root;
            }
            else
            {
                olderId = SelectPredecessor(walk, revision, item, options.FollowMergedParents, out var olderItem, out bool throughSecond);
                if (olderId is null)
                {
                    change = item is null ? FileChangeKind.Unchanged : FileChangeKind.Unverified;
                    end = HistoryStop.MissingManifest;
                }
                else
                {
                    change = ChangeBetween(item, olderItem);
                    if (throughSecond) mergeParent = olderId;
                }
            }
            // A merge generation that switched the lineage is always listed, even when the entry itself is
            // unchanged, so the reader can see where the lineage entered the merged parent.
            if (options.IncludeUnchanged || change != FileChangeKind.Unchanged || mergeParent != null)
            {
                if (options.Limit > 0 && versions.Count >= options.Limit)
                {
                    stop = HistoryStop.Limit;
                    resume = current;
                    break;
                }
                bool boundary = end is HistoryStop.Truncated or HistoryStop.MissingManifest;
                versions.Add(Version(revision, item, change, mergeParent, boundary, ct));
            }
            if (end is { } reason)
            {
                stop = reason;
                resume = null;
                break;
            }
            next = olderId;
        }
        return new FileHistoryPage
        {
            Head = head,
            Path = relative,
            Versions = versions.AsReadOnly(),
            Resume = resume,
            Stop = stop,
            Inspected = inspected
        };
    }

    /// <summary>Distinct content versions of one path along a branch head, newest first. Each record names the
    /// generation that produced the content and the payload owner, so older bytes stay reachable through
    /// <see cref="OpenFileVersion"/> while the store still retains them.</summary>
    public FileContentPage GetFileContents(string branch, string path, FileContentOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var access = Enter(ct);
        return FileContentsCore(Head(branch), path, options ?? new(), ct);
    }

    /// <summary>Distinct content versions of one path along the ancestry of a generation, newest first.</summary>
    public FileContentPage GetFileContents(GenerationId head, string path, FileContentOptions? options = null, CancellationToken ct = default)
    {
        _ = head.Key;
        using var access = Enter(ct);
        return FileContentsCore(head, path, options ?? new(), ct);
    }

    private FileContentPage FileContentsCore(GenerationId head, string path, FileContentOptions options, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Limit);
        if (options.ContinueFrom is { } continued) _ = continued.Key;
        string relative = ReFS.CheckedRelative(path);
        var walk = new FileHistoryWalk(this, relative, ct);
        var versions = new List<FileContentVersion>();
        GenerationId? next = options.ContinueFrom ?? head;
        int inspected = 0;
        var stop = HistoryStop.Limit;
        GenerationId? resume = null;
        while (next is { } current)
        {
            ct.ThrowIfCancellationRequested();
            if (inspected >= options.MaxGenerations)
            {
                stop = HistoryStop.Limit;
                resume = current;
                break;
            }
            if (!walk.TryVisit(current, out var revision, out var item))
            {
                stop = HistoryStop.MissingManifest;
                break;
            }
            inspected++;
            GenerationId? olderId = null;
            FileChangeKind change;
            HistoryStop? end = null;
            if (revision.HistoryTruncated)
            {
                change = FileChangeKind.Unverified;
                end = HistoryStop.Truncated;
            }
            else if (revision.LogicalParents.Length == 0)
            {
                change = FileChangeKind.Created;
                end = HistoryStop.Root;
            }
            else
            {
                olderId = SelectPredecessor(walk, revision, item, options.FollowMergedParents, out var olderItem, out _);
                if (olderId is null)
                {
                    change = FileChangeKind.Unverified;
                    end = HistoryStop.MissingManifest;
                }
                else change = ContentChange(item, olderItem);
            }
            if (item?.Entry.Kind == EntryKind.File && change != FileChangeKind.Unchanged)
            {
                if (options.Limit > 0 && versions.Count >= options.Limit)
                {
                    stop = HistoryStop.Limit;
                    resume = current;
                    break;
                }
                versions.Add(new FileContentVersion
                {
                    Sha256 = item.Entry.Sha256!,
                    Length = item.Entry.Length,
                    Generation = revision.Id,
                    CreatedUtc = revision.CreatedUtc,
                    Change = change,
                    Owner = item.Owner!.Value,
                    PayloadPath = item.SourcePath,
                    Readable = VersionAvailable(revision.Id, item, ct),
                    SnapshotOnly = item.Entry.SnapshotOnly,
                    DataReclaimed = File.Exists(ExpiredPath(revision.Id)),
                    Commit = revision.Commit
                });
            }
            if (end is { } reason)
            {
                stop = reason;
                resume = null;
                break;
            }
            next = olderId;
        }
        return new FileContentPage
        {
            Head = head,
            Path = relative,
            Versions = versions.AsReadOnly(),
            Resume = resume,
            Stop = stop,
            Inspected = inspected
        };
    }

    /// <summary>Generations of a branch's mainline, newest first. A merged side branch is not flattened into
    /// the list: the merge row shows both logical parents and the second one can be listed explicitly.</summary>
    public GenerationListPage ListGenerations(string branch, GenerationListOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var access = Enter(ct);
        return ListGenerationsCore(Head(branch), options ?? new(), ct);
    }

    /// <summary>Generations reached from one head by first logical parents, newest first.</summary>
    public GenerationListPage ListGenerations(GenerationId head, GenerationListOptions? options = null, CancellationToken ct = default)
    {
        _ = head.Key;
        using var access = Enter(ct);
        return ListGenerationsCore(head, options ?? new(), ct);
    }

    private GenerationListPage ListGenerationsCore(GenerationId head, GenerationListOptions options, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Limit);
        if (options.ContinueFrom is { } continued) _ = continued.Key;
        var rows = new List<RevisionInfo>();
        GenerationId? next = options.ContinueFrom ?? head;
        int inspected = 0;
        var stop = HistoryStop.Limit;
        GenerationId? resume = null;
        while (next is { } current)
        {
            ct.ThrowIfCancellationRequested();
            if (inspected >= options.MaxGenerations)
            {
                stop = HistoryStop.Limit;
                resume = current;
                break;
            }
            Revision revision;
            try { revision = ReadRevision(current); }
            catch (FileNotFoundException) { stop = HistoryStop.MissingManifest; break; }
            catch (DirectoryNotFoundException) { stop = HistoryStop.MissingManifest; break; }
            inspected++;
            if (options.Limit > 0 && rows.Count >= options.Limit)
            {
                stop = HistoryStop.Limit;
                resume = current;
                break;
            }
            rows.Add(Info(revision));
            if (revision.HistoryTruncated)
            {
                stop = HistoryStop.Truncated;
                resume = null;
                break;
            }
            if (revision.LogicalParents.Length == 0)
            {
                stop = HistoryStop.Root;
                resume = null;
                break;
            }
            next = revision.LogicalParents[0];
        }
        return new GenerationListPage { Generations = rows.AsReadOnly(), Resume = resume, Stop = stop, Inspected = inspected };
    }

    /// <summary>Logical diff of two generations through the verified replay of both manifests. Only metadata
    /// is needed, so generations whose payloads were reclaimed still compare. Snapshot-only entries are
    /// hidden unless <paramref name="includeSnapshotOnly"/> is set, like every ordinary manifest comparison.</summary>
    public IReadOnlyList<TreeChange> DiffLogical(GenerationId from, GenerationId to, bool includeSnapshotOnly = false)
    {
        _ = from.Key;
        _ = to.Key;
        using var access = Enter();
        // A ChangeSet overlay already holds both validated views. Confirm the entire storage chain on
        // disk before touching it; a history cut invalidates this proof. No need to hash two full trees.
        var cached = readView;
        if (cached?.State is { Origin: { Proof: { } originProof } prior } tip &&
            ReferenceEquals(prior.Items.Base, tip.Items.Base) &&
            ((cached.Chain[0].Id == to && originProof[0].Id == from) || (cached.Chain[0].Id == from && originProof[0].Id == to)) &&
            cached.Chain.Length > originProof.Length && cached.Chain[^originProof.Length].Id == originProof[0].Id && Matches(cached.Chain, default))
        {
            var (left, right) = cached.Chain[0].Id == to ? (prior.Items, tip.Items) : (tip.Items, prior.Items);
            var rows = new List<TreeChange>();
            foreach (string name in tip.Items.ChangedNames.Union(prior.Items.ChangedNames, ReFS.PathComparer))
            {
                var a = left.Get(name)?.Entry;
                var b = right.Get(name)?.Entry;
                if (!includeSnapshotOnly && (a?.SnapshotOnly == true || b?.SnapshotOnly == true)) continue;
                if (a == null && b == null) continue;
                if (a == null || b == null || a with { FileId = null } != b with { FileId = null })
                    rows.Add(new(a?.RelativePath ?? b!.RelativePath, a, b));
            }
            rows.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            return rows;
        }
        var before = Load(from).Tree();
        var after = Load(to).Tree();
        return before.Compare(after, includeSnapshotOnly);
    }
}
