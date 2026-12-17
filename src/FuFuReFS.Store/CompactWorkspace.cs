using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuReFS.Store;

public sealed record CompactEntry(string Path, string Sha256, long Length, string? PackId, string? ExtentId);

public enum CompactOperationKind { CreateDirectory, Delete, Move, Copy }

public sealed record CompactOperation(CompactOperationKind Kind, string Path, string? Target = null, bool Recursive = false, bool Overwrite = false);

public sealed record CompactHead(string Revision, IReadOnlyList<CompactEntry> Changes)
{
    public IReadOnlyList<CompactOperation> Operations { get; init; } = [];
}

public sealed partial class SnapshotStore
{
    /// <summary>Open a durable, private compact editing area outside the v2 store. The caller retains the
    /// base generation (normally the branch head). No published owner is ever replaced by a pointer file.</summary>
    public CompactWorkspace OpenCompactWorkspace(string branch, GenerationId basis, string directory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var gate = Enter(ct);
        _ = Head(branch);
        _ = ReadItems(basis, ct);
        return new(this, branch, basis, CheckRoot(directory), ct);
    }

    internal Item[] CompactBaseItems(GenerationId basis, CancellationToken ct)
    {
        using var guard = Enter(ct);
        return ReadItems(basis, ct).Values.ToArray();
    }

    internal EntryPolicy CompactPolicyOf(string path) => PolicyOf(path);
}

/// <summary>Restartable, private compact overlay. Small batches are packed, large splices use CDC extents, and
/// tracked structural operations (CreateDirectory, Move, Copy, Delete) are recorded in exact order and replayed
/// into ChangeSet on Publish. Changes have their own CAS token; Publish additionally requires the exact base
/// branch generation. No automatic publication, source pin, background process or hidden cleanup.</summary>
/// <remarks>Concurrency: the draft pointer is replaced atomically and always opened with FileShare.Delete, so
/// reading the latest committed draft takes no lock and never waits for a write, a publication or a collection.
/// Object readers share one read gate, so they overlap each other and every writer, and a collection waits for
/// them: no object a reader has resolved can be reclaimed underneath it. Writers and collections serialize on
/// the mutation gate, which keeps the CAS single-winner and forbids double publication. The gates are lock
/// files next to the draft, so all of this holds across processes too; a process of the previous release still
/// shares the mutation gate, but its non-POSIX rename can fail cleanly while a reader holds the pointer open
/// instead of ever exposing a partial draft.</remarks>
public sealed class CompactWorkspace
{
    private sealed record Draft(string Format, string Store, string Branch, GenerationId Basis, CompactEntry[] Changes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompactOperation[]? Operations = null);

    private sealed record StructuralNode(string Path, EntryKind Kind, EntryPolicy Policy, string? BasisPath, TreeEntry? BasisEntry);

    private const string Format = "FuFuReFS.Compact/1";
    private readonly SnapshotStore store;
    private readonly SmallPackStore packs;
    private readonly ExtentStore extents;
    public string DirectoryPath { get; }
    public string Branch { get; }
    public GenerationId Basis { get; }
    private string Pointer => Path.Combine(DirectoryPath, "draft");

    // The mutation gate excludes every other writer and every collection, in this process and in any other.
    private IDisposable Lock(CancellationToken ct) => CompactLock.Mutation(DirectoryPath, ct);

    // Readers share the read gate: any number of them overlap each other and the writers, and only a
    // collection excludes them. Taken before the pack, extent and store gates, never after them.
    private FileStream Reader(CancellationToken ct) => CompactLock.Open(DirectoryPath, CompactLock.Read, false, ct);

    internal CompactWorkspace(SnapshotStore store, string branch, GenerationId basis, string directory, CancellationToken ct)
    {
        this.store = store;
        Branch = branch;
        Basis = basis;
        DirectoryPath = ReFS.PrivateDirectory(directory);
        using var gate = Lock(ct);
        if (!File.Exists(Pointer))
        {
            if (Directory.EnumerateFileSystemEntries(directory)
                .Any(p => Path.GetFileName(p) is not (CompactLock.Draft or CompactLock.Read)))
                throw new IOException("A compact workspace requires a private empty directory.");
            Save([], [], ct);
        }
        _ = Load();
        packs = new(Path.Combine(directory, "small"), new() { Compression = SmallPackCompression.Brotli });
        extents = new(Path.Combine(directory, "large"));
    }

    /// <summary>Reads the latest committed draft. The pointer is a single atomically replaced file opened with
    /// FileShare.Read | FileShare.Delete, so a reader sees one complete draft and never waits for a running
    /// write, publication or collection.</summary>
    public CompactHead Head(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Load();
    }

    // Every damage of the draft itself is reported as InvalidDataException: a short file, a checksum that does
    // not match its body, a body that is not the draft JSON, a foreign binding and a malformed record.
    private CompactHead Load(string? expected = null)
    {
        ReFS.NoLinks(Pointer);
        string token;
        Draft? draft;
        try
        {
            using var file = new FileStream(Pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> digest = stackalloc byte[32];
            file.ReadExactly(digest);
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(digest)) throw new InvalidDataException("Invalid compact draft checksum.");
            file.Position = 32;
            draft = JsonSerializer.Deserialize<Draft>(file);
            token = Convert.ToHexString(digest);
        }
        catch (EndOfStreamException e) { throw new InvalidDataException("Truncated compact draft.", e); }
        catch (JsonException e) { throw new InvalidDataException("Damaged compact draft body.", e); }
        if (draft?.Format != Format || draft.Store != store.Root || draft.Branch != Branch || draft.Basis != Basis || draft.Changes == null)
            throw new InvalidDataException("Compact workspace belongs to a different store, branch or generation.");
        var names = new HashSet<string>(ReFS.PathComparer);
        foreach (var row in draft.Changes)
        {
            if (row == null || row.Length < 0 || !ReFS.IsDigest(row.Sha256) || !IsDraftPath(row.Path) ||
                (row.PackId == null) == (row.ExtentId == null) ||
                row.PackId != null && !SmallPackStore.IsPackId(row.PackId) ||
                row.ExtentId != null && !Guid.TryParseExact(row.ExtentId, "N", out _) ||
                !names.Add(row.Path))
                throw new InvalidDataException("Invalid compact file record.");
        }
        var ops = draft.Operations ?? [];
        foreach (var op in ops)
        {
            if (op == null || !IsDraftPath(op.Path)) throw new InvalidDataException("Invalid compact operation.");
            switch (op.Kind)
            {
                case CompactOperationKind.CreateDirectory:
                    if (op.Target != null || op.Recursive || op.Overwrite) throw new InvalidDataException("Invalid compact operation.");
                    break;
                case CompactOperationKind.Delete:
                    if (op.Target != null || op.Overwrite) throw new InvalidDataException("Invalid compact operation.");
                    break;
                case CompactOperationKind.Move:
                    if (!IsDraftPath(op.Target) || op.Recursive || op.Overwrite) throw new InvalidDataException("Invalid compact operation.");
                    break;
                case CompactOperationKind.Copy:
                    if (!IsDraftPath(op.Target) || op.Recursive) throw new InvalidDataException("Invalid compact operation.");
                    break;
                default:
                    throw new InvalidDataException("Invalid compact operation.");
            }
        }
        if (expected != null && expected != token) throw new InvalidOperationException("The compact draft changed.");
        return new(token, Array.AsReadOnly(draft.Changes)) { Operations = Array.AsReadOnly(ops) };
    }

    // A stored path is already canonical, so a damaged record can never act as a lookup alias or an escape.
    private static bool IsDraftPath(string? path)
    {
        if (path == null) return false;
        try { return SnapshotStore.ChangePath(path) == path; }
        catch (ArgumentException) { return false; }
    }

    private CompactHead Save(IEnumerable<CompactEntry> entries, IReadOnlyList<CompactOperation> operations, CancellationToken ct)
    {
        var values = entries.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
        var ops = operations.Count == 0 ? null : operations.ToArray();
        var data = JsonSerializer.SerializeToUtf8Bytes(new Draft(Format, store.Root, Branch, Basis, values, ops));
        var digest = SHA256.HashData(data);
        ct.ThrowIfCancellationRequested();
        AtomicFiles.Write(Pointer, file => { file.Write(digest); file.Write(data); }, publish: CompactPointer.Publish);
        return new(Convert.ToHexString(digest), Array.AsReadOnly(values))
        {
            Operations = ops == null ? [] : Array.AsReadOnly(ops)
        };
    }

    private (Dictionary<string, CompactEntry> Changes, List<CompactOperation> Operations) Edit(string expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(expected);
        var head = Load(expected);
        return (head.Changes.ToDictionary(x => x.Path, ReFS.PathComparer), [.. head.Operations]);
    }

    // Projects the structural-only layer (Basis + recorded Operations) in exact order.
    private Dictionary<string, StructuralNode> ProjectStructural(IReadOnlyList<CompactOperation> operations, CancellationToken ct)
    {
        var baseItems = store.CompactBaseItems(Basis, ct);
        var map = new Dictionary<string, StructuralNode>(baseItems.Length, ReFS.PathComparer);
        foreach (var item in baseItems)
        {
            ct.ThrowIfCancellationRequested();
            map[item.Path] = new(item.Path, item.Entry.Kind, item.Policy, item.Path, item.Entry);
        }
        foreach (var op in operations)
        {
            ct.ThrowIfCancellationRequested();
            ApplyStructural(map, op, ct);
        }
        return map;
    }

    private static void ApplyStructural(Dictionary<string, StructuralNode> map, CompactOperation op, CancellationToken ct)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        switch (op.Kind)
        {
            case CompactOperationKind.CreateDirectory:
                map[op.Path] = new(op.Path, EntryKind.Directory, EntryPolicy.Track, null, null);
                return;
            case CompactOperationKind.Delete:
            {
                if (!map.TryGetValue(op.Path, out var root)) throw new InvalidDataException("Invalid compact delete operation: " + op.Path);
                map.Remove(op.Path);
                if (root.Kind == EntryKind.Directory)
                {
                    string prefix = root.Path + Path.DirectorySeparatorChar;
                    foreach (var key in map.Keys.Where(k => k.StartsWith(prefix, comparison)).ToArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        map.Remove(key);
                    }
                }
                return;
            }
            case CompactOperationKind.Move:
            case CompactOperationKind.Copy:
            {
                if (!map.TryGetValue(op.Path, out var root)) throw new InvalidDataException("Invalid compact transfer source: " + op.Path);
                string dest = op.Target!;
                var subtree = new List<StructuralNode> { root };
                if (root.Kind == EntryKind.Directory)
                {
                    string prefix = root.Path + Path.DirectorySeparatorChar;
                    foreach (var node in map.Values)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (node.Path.StartsWith(prefix, comparison)) subtree.Add(node);
                    }
                }
                if (op.Kind == CompactOperationKind.Copy && op.Overwrite) map.Remove(dest);
                foreach (var node in subtree)
                {
                    ct.ThrowIfCancellationRequested();
                    string nextPath = dest + node.Path[root.Path.Length..];
                    map[nextPath] = node with { Path = nextPath };
                    if (op.Kind == CompactOperationKind.Move) map.Remove(node.Path);
                }
                return;
            }
        }
    }

    private void RequireParentDirectory(Dictionary<string, StructuralNode> structural, string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        if (parent.Length == 0) return;
        if (!structural.TryGetValue(parent, out var dir) || dir.Kind != EntryKind.Directory || dir.Policy != EntryPolicy.Track || dir.Path != parent)
            throw new DirectoryNotFoundException(parent);
    }

    private StructuralNode? CheckWritableFile(Dictionary<string, StructuralNode> structural, Dictionary<string, CompactEntry> draft, string path)
    {
        RequireParentDirectory(structural, path);
        if (store.CompactPolicyOf(path) != EntryPolicy.Track)
            throw new IOException("Use the exact name of a tracked regular file: " + path);
        if (structural.TryGetValue(path, out var current))
        {
            if (current.Kind != EntryKind.File || current.Policy != EntryPolicy.Track || current.Path != path)
                throw new IOException("Use the exact name of a tracked regular file: " + path);
        }
        if (draft.TryGetValue(path, out var existing) && existing.Path != path)
            throw new IOException("Use the exact name of a tracked regular file: " + path);
        return current;
    }

    private (EntryKind Kind, StructuralNode? Structural, CompactEntry? Draft) CheckTrackedExisting(
        Dictionary<string, StructuralNode> structural, Dictionary<string, CompactEntry> draft, string path)
    {
        RequireParentDirectory(structural, path);
        if (store.CompactPolicyOf(path) != EntryPolicy.Track)
            throw new IOException("Untracked path: " + path);
        bool hasStruct = structural.TryGetValue(path, out var sNode);
        bool hasDraft = draft.TryGetValue(path, out var dNode);
        if (!hasStruct && !hasDraft) throw new FileNotFoundException(path);
        if (hasStruct)
        {
            if (sNode!.Policy != EntryPolicy.Track || sNode.Kind is not (EntryKind.File or EntryKind.Directory) || sNode.Path != path)
                throw new IOException("Unsupported or mismatched path: " + path);
        }
        if (hasDraft && dNode!.Path != path)
            throw new IOException("Use the exact name of a tracked regular file: " + path);
        return (hasStruct ? sNode!.Kind : EntryKind.File, sNode, dNode);
    }

    private static List<string> CheckSubtree(Dictionary<string, StructuralNode> structural, Dictionary<string, CompactEntry> draft,
        string dirPath, bool requireEmpty, CancellationToken ct)
    {
        string prefix = dirPath + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var draftChildren = new List<string>();
        foreach (var node in structural.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!node.Path.StartsWith(prefix, comparison)) continue;
            if (requireEmpty) throw new IOException("Directory not empty: " + dirPath);
            if (node.Policy != EntryPolicy.Track || node.Kind is not (EntryKind.File or EntryKind.Directory))
                throw new IOException("Subtree contains unsupported or untracked entry: " + node.Path);
        }
        foreach (var entry in draft.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Path.StartsWith(prefix, comparison)) continue;
            if (requireEmpty) throw new IOException("Directory not empty: " + dirPath);
            draftChildren.Add(entry.Path);
        }
        return draftChildren;
    }

    /// <summary>Atomically stage a set of small files (up to 64 KiB each) in immutable packs.</summary>
    public CompactHead WriteBatch(string expected, IEnumerable<KeyValuePair<string, ReadOnlyMemory<byte>>> files, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        var structural = ProjectStructural(ops, ct);
        // Consume each memory before asking its enumerator for the next (potentially reused) buffer.
        var inputs = files.Select(pair =>
        {
            string path = SnapshotStore.ChangePath(pair.Key);
            CheckWritableFile(structural, draft, path);
            return SmallPackInput.FromBytes(path, pair.Value);
        });
        foreach (var pack in packs.Build(inputs, ct))
            foreach (var row in pack.Entries) draft[row.Path] = new(row.Path, row.Sha256, row.Length, pack.PackId, null);
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Stream a new or replacement file into the extent tier.</summary>
    public CompactHead Write(string expected, string path, Stream content, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        var structural = ProjectStructural(ops, ct);
        CheckWritableFile(structural, draft, path);
        var file = extents.Put(Guid.NewGuid().ToString("N"), content, ct);
        draft[path] = new(path, file.Sha256, file.Length, null, file.FileId);
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Only the first splice imports a v2 owner. Further edits reuse unaffected chunks.</summary>
    public CompactHead ReplaceRange(string expected, string path, long offset, long remove, Stream content, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(remove);
        var structural = ProjectStructural(ops, ct);
        var before = CheckWritableFile(structural, draft, path);
        draft.TryGetValue(path, out var item);
        long length = item?.Length ?? before?.BasisEntry?.Length ?? throw new FileNotFoundException(path);
        if (offset > length || remove > length - offset) throw new ArgumentOutOfRangeException(nameof(remove));
        string id = Guid.NewGuid().ToString("N");
        if (item != null)
        {
            if (item.ExtentId != null) Check(item, extents.Fork(item.ExtentId, id, ct));
            else
            {
                using var input = new MemoryStream(ReadPacked(item, ct), writable: false);
                Check(item, extents.Put(id, input, ct));
            }
        }
        else
        {
            string basisPath = before!.BasisPath ?? throw new FileNotFoundException(path);
            using var source = store.OpenRead(Basis, basisPath);
            var initial = extents.Put(id, source, ct);
            if (initial.Length != before.BasisEntry!.Length || initial.Sha256 != before.BasisEntry.Sha256)
                throw new InvalidDataException("Damaged base file.");
        }
        var file = extents.ReplaceRange(id, offset, remove, content, ct);
        draft[path] = new(path, file.Sha256, file.Length, null, id);
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Create an empty tracked directory whose parent already exists in the draft view.</summary>
    public CompactHead CreateDirectory(string expected, string path, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        var structural = ProjectStructural(ops, ct);
        RequireParentDirectory(structural, path);
        if (store.CompactPolicyOf(path) != EntryPolicy.Track)
            throw new IOException("Untracked directory path: " + path);
        if (structural.ContainsKey(path) || draft.ContainsKey(path))
            throw new IOException("Destination exists: " + path);
        ops.Add(new(CompactOperationKind.CreateDirectory, path));
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Delete a tracked regular file or link-free tracked directory (requiring recursive=true when non-empty).</summary>
    public CompactHead Delete(string expected, string path, bool recursive = false, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        var structural = ProjectStructural(ops, ct);
        var (kind, sNode, _) = CheckTrackedExisting(structural, draft, path);
        if (kind == EntryKind.Directory)
        {
            var draftChildren = CheckSubtree(structural, draft, path, requireEmpty: !recursive, ct);
            foreach (var child in draftChildren) draft.Remove(child);
        }
        else draft.Remove(path);
        if (sNode != null) ops.Add(new(CompactOperationKind.Delete, path, Recursive: recursive));
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Move a tracked regular file or link-free tracked subtree. Explicit overwrite applies only to a
    /// regular file moved onto another tracked regular file.</summary>
    public CompactHead Move(string expected, string from, string to, bool overwrite = false, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        from = SnapshotStore.ChangePath(from);
        to = SnapshotStore.ChangePath(to);
        var structural = ProjectStructural(ops, ct);
        var (kind, sFrom, dFrom) = CheckTrackedExisting(structural, draft, from);
        RequireParentDirectory(structural, to);
        if (store.CompactPolicyOf(to) != EntryPolicy.Track)
            throw new IOException("Untracked destination path: " + to);
        string prefix = from + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (ReFS.PathComparer.Equals(to, from) || to.StartsWith(prefix, comparison))
            throw new IOException("Destination is the source or inside it: " + to);
        bool toHasStruct = structural.TryGetValue(to, out var sTo);
        bool toHasDraft = draft.ContainsKey(to);
        if (toHasStruct || toHasDraft)
        {
            EntryKind toKind = toHasStruct ? sTo!.Kind : EntryKind.File;
            if (!overwrite || kind != EntryKind.File || toKind != EntryKind.File)
                throw new IOException("Destination exists: " + to);
            if (toHasStruct && (sTo!.Policy != EntryPolicy.Track || sTo.Path != to))
                throw new IOException("Use the exact name of a tracked regular file: " + to);
            if (draft.TryGetValue(to, out var dTo) && dTo.Path != to)
                throw new IOException("Use the exact name of a tracked regular file: " + to);
            draft.Remove(to);
            if (toHasStruct) ops.Add(new(CompactOperationKind.Delete, to));
        }

        if (kind == EntryKind.Directory)
        {
            var draftChildren = CheckSubtree(structural, draft, from, requireEmpty: false, ct);
            foreach (var node in structural.Values)
            {
                if (!node.Path.StartsWith(prefix, comparison)) continue;
                string movedPath = to + node.Path[from.Length..];
                if (store.CompactPolicyOf(movedPath) != EntryPolicy.Track)
                    throw new IOException("Untracked destination path: " + movedPath);
            }
            var movedDrafts = new List<CompactEntry>(draftChildren.Count);
            foreach (var child in draftChildren)
            {
                string movedPath = to + child[from.Length..];
                if (store.CompactPolicyOf(movedPath) != EntryPolicy.Track)
                    throw new IOException("Untracked destination path: " + movedPath);
                movedDrafts.Add(draft[child] with { Path = movedPath });
                draft.Remove(child);
            }
            foreach (var entry in movedDrafts) draft[entry.Path] = entry;
        }
        else if (dFrom != null)
        {
            draft.Remove(from);
            draft[to] = dFrom with { Path = to };
        }

        if (sFrom != null) ops.Add(new(CompactOperationKind.Move, from, to));
        return Save(draft.Values, ops, ct);
    }

    /// <summary>Copy a tracked regular file or link-free tracked subtree. Explicit overwrite applies only to a
    /// regular file copied onto another tracked regular file.</summary>
    public CompactHead Copy(string expected, string from, string to, bool overwrite = false, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        from = SnapshotStore.ChangePath(from);
        to = SnapshotStore.ChangePath(to);
        var structural = ProjectStructural(ops, ct);
        var (kind, sFrom, dFrom) = CheckTrackedExisting(structural, draft, from);
        RequireParentDirectory(structural, to);
        if (store.CompactPolicyOf(to) != EntryPolicy.Track)
            throw new IOException("Untracked destination path: " + to);
        string prefix = from + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (ReFS.PathComparer.Equals(to, from) || to.StartsWith(prefix, comparison))
            throw new IOException("Destination is the source or inside it: " + to);
        bool toHasStruct = structural.TryGetValue(to, out var sTo);
        bool toHasDraft = draft.ContainsKey(to);
        if (toHasStruct || toHasDraft)
        {
            EntryKind toKind = toHasStruct ? sTo!.Kind : EntryKind.File;
            if (!overwrite || kind != EntryKind.File || toKind != EntryKind.File)
                throw new IOException("Destination exists: " + to);
            if (toHasStruct && (sTo!.Policy != EntryPolicy.Track || sTo.Path != to))
                throw new IOException("Use the exact name of a tracked regular file: " + to);
            if (draft.TryGetValue(to, out var dTo) && dTo.Path != to)
                throw new IOException("Use the exact name of a tracked regular file: " + to);
            draft.Remove(to);
        }

        if (kind == EntryKind.Directory)
        {
            var draftChildren = CheckSubtree(structural, draft, from, requireEmpty: false, ct);
            foreach (var node in structural.Values)
            {
                if (!node.Path.StartsWith(prefix, comparison)) continue;
                string copiedPath = to + node.Path[from.Length..];
                if (store.CompactPolicyOf(copiedPath) != EntryPolicy.Track)
                    throw new IOException("Untracked destination path: " + copiedPath);
            }
            foreach (var child in draftChildren)
            {
                string copiedPath = to + child[from.Length..];
                if (store.CompactPolicyOf(copiedPath) != EntryPolicy.Track)
                    throw new IOException("Untracked destination path: " + copiedPath);
                draft[copiedPath] = draft[child] with { Path = copiedPath };
            }
        }
        else if (dFrom != null)
        {
            draft[to] = dFrom with { Path = to };
        }

        if (sFrom != null) ops.Add(new(CompactOperationKind.Copy, from, to, Overwrite: overwrite));
        else if (toHasStruct) ops.Add(new(CompactOperationKind.Delete, to));
        return Save(draft.Values, ops, ct);
    }

    private static void Check(CompactEntry entry, ExtentFile file)
    {
        if (file.Length != entry.Length || file.Sha256 != entry.Sha256) throw new InvalidDataException("Compact extent binding mismatch.");
    }
    private byte[] ReadPacked(CompactEntry item, CancellationToken ct)
    {
        var bytes = packs.ReadDigest(item.PackId!, item.Sha256, ct);
        if (bytes.LongLength != item.Length) throw new InvalidDataException("Packed length mismatch.");
        return bytes;
    }
    private void CopyExtent(CompactEntry item, Stream destination, CancellationToken ct)
    {
        extents.CopyDraft(item, destination, ct);
    }
    /// <summary>Copies one file from the committed draft, or from the base generation (resolving any draft
    /// moves, copies or deletions) when the draft did not rewrite its bytes. Concurrent copies overlap:
    /// the copy holds the shared read gate and never the mutation gate.</summary>
    public void CopyTo(string path, Stream destination, CancellationToken ct = default)
    {
        path = SnapshotStore.ChangePath(path);
        using var reader = Reader(ct);
        var head = Load();
        var item = head.Changes.FirstOrDefault(i => ReFS.PathComparer.Equals(i.Path, path));
        if (item == null)
        {
            string sourcePath = path;
            if (head.Operations.Count != 0)
            {
                var structural = ProjectStructural(head.Operations, ct);
                if (!structural.TryGetValue(path, out var node) || node.Kind != EntryKind.File || node.BasisPath == null)
                    throw new FileNotFoundException(path);
                sourcePath = node.BasisPath;
            }
            using var input = store.OpenRead(Basis, sourcePath);
            byte[] buffer = new byte[128 * 1024];
            int read;
            while ((read = input.Read(buffer)) != 0) { ct.ThrowIfCancellationRequested(); destination.Write(buffer, 0, read); }
        }
        else if (item.ExtentId == null) destination.Write(ReadPacked(item, ct));
        else CopyExtent(item, destination, ct);
    }

    /// <summary>Publish reviewed contents and structural operations to standard v2 with full staging and readback.
    /// The draft remains intact even on success; repeat publication cannot advance an already moved branch.</summary>
    public PublishResult Publish(string expected, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var (draft, ops) = Edit(expected);
        ct.ThrowIfCancellationRequested();
        var observed = store.Head(Branch);
        if (observed != Basis) return new(false, observed);
        using var changes = store.BeginChanges(Branch, Basis);
        foreach (var op in ops)
        {
            ct.ThrowIfCancellationRequested();
            switch (op.Kind)
            {
                case CompactOperationKind.CreateDirectory:
                    changes.CreateDirectory(op.Path);
                    break;
                case CompactOperationKind.Delete:
                    changes.Delete(op.Path, op.Recursive);
                    break;
                case CompactOperationKind.Move:
                    changes.Move(op.Path, op.Target!);
                    break;
                case CompactOperationKind.Copy:
                    changes.Copy(op.Path, op.Target!, op.Overwrite);
                    break;
            }
        }
        foreach (var group in draft.Values.GroupBy(file => file.PackId))
        {
            if (group.Key is { } packId)
            {
                changes.StagePack(packs, packId, group, ct);
                continue;
            }
            foreach (var file in group)
            {
                ct.ThrowIfCancellationRequested();
                changes.StageExtent(file, stream => CopyExtent(file, stream, ct), ct);
            }
        }
        return changes.Commit(ct);
    }

    /// <summary>Remove only objects unreachable from this private overlay. No v2 payloads are touched.
    /// Collection holds both workspace gates, so it excludes every writer and every reader: a reader can never
    /// lose the pack or extent it just resolved, and a write can never publish over a half-collected area.</summary>
    public (SmallPackCollection Packs, ExtentCollection Extents) Collect(CancellationToken ct = default)
    {
        using var gate = CompactLock.Mutation(DirectoryPath, ct, collect: true);
        var head = Load();
        return (packs.Collect(head.Changes.Select(x => x.PackId).OfType<string>(), ct),
            extents.Collect(head.Changes.Select(x => x.ExtentId).OfType<string>(), ct));
    }
}

public sealed partial class SmallPackStore
{
    // One shared GC lock, index and data handle per pack. Each slice is independently verified
    // before ownership of its freshly allocated buffer passes to the private change set.
    internal IEnumerable<(string Path, byte[] Content)> ReadDraftPack(string packId, IEnumerable<CompactEntry> entries, CancellationToken ct)
    {
        CheckPackId(packId);
        using var gate = Enter(exclusive: false, ct);
        var reader = LoadReader(packId, ct);
        using var data = OpenPack(packId, reader.DataLength);
        foreach (var file in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.TryGetDigest(file.Sha256, out var slice) || slice.Length != file.Length)
                throw new InvalidDataException("Compact pack binding mismatch: " + file.Path);
            yield return (file.Path, ReadSlice(data, packId, reader.DataLength, slice, ct));
        }
    }
}

public sealed partial class ChangeSet
{
    internal void StagePack(SmallPackStore packs, string packId, IEnumerable<CompactEntry> files, CancellationToken ct)
    {
        foreach (var (path, bytes) in packs.ReadDraftPack(packId, files, ct))
            Add(new(Kind.Write, path, Bytes: bytes));
    }

    internal void StageExtent(CompactEntry entry, Action<Stream> copy, CancellationToken ct)
    {
        if (entry.Length > store.Options.MaxLogicalBytes) throw new NotSupportedException("Extent exceeds store quota.");
        ReFS.NoLinks(Path.Combine(store.Root, "locks"));
        var spool = new FileStream(store.PathIn("locks", $".input-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            copy(spool);
            spool.Flush(true);
            spool.Position = 0;
            if (ReFS.HashFile(spool, ct, out long length) != entry.Sha256 || length != entry.Length)
                throw new InvalidDataException("Corrupt staged extent.");
            Add(new(Kind.Write, entry.Path, Input: new(spool, length, entry.Sha256)));
        }
        catch { spool.Dispose(); throw; }
    }
}
