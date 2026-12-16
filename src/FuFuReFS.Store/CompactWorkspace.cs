using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

public sealed record CompactEntry(string Path, string Sha256, long Length, string? PackId, string? ExtentId);
public sealed record CompactHead(string Revision, IReadOnlyList<CompactEntry> Changes);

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

    // Validate all names against one verified snapshot, including exact spelling on Windows.
    internal Func<string, TreeEntry?> CompactPathCheck(GenerationId basis, CancellationToken ct)
    {
        using var guard = Enter(ct);
        var items = ReadItems(basis, ct);
        return path =>
        {
            ct.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(path)!;
            if (parent.Length != 0 && (items.Get(parent) is not { Entry.Kind: EntryKind.Directory, Policy: EntryPolicy.Track } dir || dir.Path != parent))
                throw new DirectoryNotFoundException(parent);
            if (PolicyOf(path) != EntryPolicy.Track || items.Get(path) is { } current &&
                (current.Entry.Kind != EntryKind.File || current.Policy != EntryPolicy.Track || current.Path != path))
                throw new IOException("Use the exact name of a tracked regular file: " + path);
            return items.Get(path)?.Entry;
        };
    }
}

/// <summary>Restartable, file-content-only overlay. Small batches are packed, large splices use CDC extents.
/// Changes have their own CAS token; Publish additionally requires the exact base branch generation.
/// No automatic publication, source pin, background process or hidden cleanup.</summary>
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
    private sealed record Draft(string Format, string Store, string Branch, GenerationId Basis, CompactEntry[] Changes);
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
            Save([], ct);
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
        if (expected != null && expected != token) throw new InvalidOperationException("The compact draft changed.");
        return new(token, Array.AsReadOnly(draft.Changes));
    }

    // A stored path is already canonical, so a damaged record can never act as a lookup alias or an escape.
    private static bool IsDraftPath(string? path)
    {
        if (path == null) return false;
        try { return SnapshotStore.ChangePath(path) == path; }
        catch (ArgumentException) { return false; }
    }

    private CompactHead Save(IEnumerable<CompactEntry> entries, CancellationToken ct)
    {
        var values = entries.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
        var data = JsonSerializer.SerializeToUtf8Bytes(new Draft(Format, store.Root, Branch, Basis, values));
        var digest = SHA256.HashData(data);
        ct.ThrowIfCancellationRequested();
        AtomicFiles.Write(Pointer, file => { file.Write(digest); file.Write(data); }, publish: CompactPointer.Publish);
        return new(Convert.ToHexString(digest), Array.AsReadOnly(values));
    }

    private Dictionary<string, CompactEntry> Edit(string expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(expected);
        return Load(expected).Changes.ToDictionary(x => x.Path, ReFS.PathComparer);
    }

    /// <summary>Atomically stage a set of small files (up to 64 KiB each) in immutable packs.</summary>
    public CompactHead WriteBatch(string expected, IEnumerable<KeyValuePair<string, ReadOnlyMemory<byte>>> files, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var gate = Lock(ct);
        var draft = Edit(expected);
        var check = store.CompactPathCheck(Basis, ct);
        // Consume each memory before asking its enumerator for the next (potentially reused) buffer.
        var inputs = files.Select(pair =>
        {
            string path = SnapshotStore.ChangePath(pair.Key);
            check(path);
            return SmallPackInput.FromBytes(path, pair.Value);
        });
        foreach (var pack in packs.Build(inputs, ct))
            foreach (var row in pack.Entries) draft[row.Path] = new(row.Path, row.Sha256, row.Length, pack.PackId, null);
        return Save(draft.Values, ct);
    }

    /// <summary>Stream a new or replacement file into the extent tier.</summary>
    public CompactHead Write(string expected, string path, Stream content, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var draft = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        store.CompactPathCheck(Basis, ct)(path);
        var file = extents.Put(Guid.NewGuid().ToString("N"), content, ct);
        draft[path] = new(path, file.Sha256, file.Length, null, file.FileId);
        return Save(draft.Values, ct);
    }

    /// <summary>Only the first splice imports a v2 owner. Further edits reuse unaffected chunks.</summary>
    public CompactHead ReplaceRange(string expected, string path, long offset, long remove, Stream content, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var draft = Edit(expected);
        path = SnapshotStore.ChangePath(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(remove);
        var before = store.CompactPathCheck(Basis, ct)(path);
        draft.TryGetValue(path, out var item);
        long length = item?.Length ?? before?.Length ?? throw new FileNotFoundException(path);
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
            using var source = store.OpenRead(Basis, path);
            var initial = extents.Put(id, source, ct);
            if (initial.Length != before!.Length || initial.Sha256 != before.Sha256) throw new InvalidDataException("Damaged base file.");
        }
        var file = extents.ReplaceRange(id, offset, remove, content, ct);
        draft[path] = new(path, file.Sha256, file.Length, null, id);
        return Save(draft.Values, ct);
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
    /// <summary>Copies one file from the committed draft, or from the base generation when the draft does not
    /// mention it. Concurrent copies overlap: the copy holds the shared read gate and never the mutation gate.</summary>
    public void CopyTo(string path, Stream destination, CancellationToken ct = default)
    {
        path = SnapshotStore.ChangePath(path);
        using var reader = Reader(ct);
        var item = Load().Changes.FirstOrDefault(i => ReFS.PathComparer.Equals(i.Path, path));
        if (item == null)
        {
            using var input = store.OpenRead(Basis, path);
            byte[] buffer = new byte[128 * 1024];
            int read;
            while ((read = input.Read(buffer)) != 0) { ct.ThrowIfCancellationRequested(); destination.Write(buffer, 0, read); }
        }
        else if (item.ExtentId == null) destination.Write(ReadPacked(item, ct));
        else CopyExtent(item, destination, ct);
    }

    /// <summary>Publish reviewed contents to standard v2 with full staging and readback. The draft remains
    /// intact even on success; repeat publication cannot advance an already moved branch.</summary>
    public PublishResult Publish(string expected, CancellationToken ct = default)
    {
        using var gate = Lock(ct);
        var draft = Edit(expected);
        ct.ThrowIfCancellationRequested();
        var observed = store.Head(Branch);
        if (observed != Basis) return new(false, observed);
        using var changes = store.BeginChanges(Branch, Basis);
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
