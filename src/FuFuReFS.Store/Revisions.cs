using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

// Mutable only inside one workspace's serialized checkpoint operation. Reopen replays a bounded journal.
internal sealed class DirectoryIndex(int capacity = 0)
{
    internal Dictionary<string, Item> Items { get; } = new(capacity, ReFS.PathComparer);
    internal Dictionary<Guid, string> Names { get; private set; } = new(capacity);
    internal Dictionary<string, HashSet<string>> Children { get; } = new(ReFS.PathComparer);
    internal bool Ambiguous { get; private set; }
    private TreeManifest? tree;
    // A private workspace has rebound these IDs, but no generation contains the vector yet.
    internal byte[]? PendingIds { get; set; }

    internal static DirectoryIndex FromSnapshot(int count, IEnumerable<Item> items, TreeManifest validated, CancellationToken ct)
    {
        var result = new DirectoryIndex(count);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            result.Set(item.Path, item);
        }
        result.tree = validated;
        return result;
    }

    internal bool BindIdentities(byte[] ids, Guid rootId)
    {
        if (rootId == Guid.Empty || ids.Length != 16L * Items.Count) return false;
        var entries = Tree().Entries; // Same ordinal path order on write and replay, regardless of insertion order.
        var names = new Dictionary<Guid, string>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var id = new Guid(ids.AsSpan(16 * i, 16));
            if (id == Guid.Empty || id == rootId || !names.TryAdd(id, entries[i].RelativePath)) return false;
        }
        foreach (var (id, path) in names)
        {
            var old = Items[path];
            Items[path] = old with { Entry = old.Entry with { FileId = id } };
        }
        Names = names;
        Ambiguous = false;
        tree = null;
        return true;
    }
    // A reusable lease keeps the first value of each path touched by its checkpoints. Capture can also
    // replace the entire index; in that case the original index stays with the lease, not the new writer.
    private Dictionary<string, Item?>? undo;
    internal void BeginLease() => undo = new(ReFS.PathComparer);
    internal void ForgetLease() => undo = null;
    internal bool RewindLease(CancellationToken ct, Dictionary<string, Item>? checkpointFiles)
    {
        var saved = undo ?? throw new InvalidOperationException("Untracked lease.");
        undo = null;
        if (Ambiguous) throw new InvalidDataException("Ambiguous workspace identity.");
        // Remove all new identities first, including both sides of swaps and case-only renames.
        foreach (var (path, prior) in saved)
        {
            ct.ThrowIfCancellationRequested();
            if (checkpointFiles != null && prior?.Entry.Kind == EntryKind.File &&
                Items.TryGetValue(path, out var current) && current.Entry.Kind == EntryKind.File &&
                current.Entry.FileId == prior.Entry.FileId && current.Path == prior.Path)
                checkpointFiles.Add(path, current);
            Set(path, null);
        }
        foreach (var old in saved.Values) if (old != null) Set(old.Path, old);
        // Every edited path is still the same named file with its original ID; no topology changes.
        return checkpointFiles?.Count == saved.Count;
    }

    internal int FileCount { get; private set; }
    internal int LinkCount { get; private set; }
    internal int InternalLinks { get; private set; }
    internal long Bytes { get; private set; }
    internal void Set(string path, Item? item)
    {
        bool removed = Items.Remove(path, out var old);
        if (!removed && item == null) return;
        undo?.TryAdd(path, old);
        tree = null;
        var parent = Path.GetDirectoryName(path)!;
        if (old != null)
        {
            if (old.Entry.FileId is Guid prior) Names.Remove(prior);
            if (old.Entry.InternalAbsolute) InternalLinks--;
            if (old.Entry.Kind is not (EntryKind.File or EntryKind.Directory)) LinkCount--;
            var siblings = Children[parent];
            siblings.Remove(path);
            if (siblings.Count == 0) Children.Remove(parent);
            if (old.Entry.Kind == EntryKind.File) { FileCount--; Bytes -= old.Entry.Length; }
        }
        if (item == null) return;
        Items.Add(path, item);
        if (item.Entry.InternalAbsolute) InternalLinks++;
        if (item.Entry.Kind is not (EntryKind.File or EntryKind.Directory)) LinkCount++;
        if (item.Entry.Kind == EntryKind.File) { FileCount++; Bytes = checked(Bytes + item.Entry.Length); }
        if (!Children.TryGetValue(parent, out var names)) Children[parent] = names = new(ReFS.PathComparer);
        names.Add(path);
        if (item.Entry.FileId is Guid id && !Names.TryAdd(id, path)) Ambiguous = true;
    }
    internal TreeManifest Tree() => tree ??= new(Items.Values.Select(i => i.Entry).ToArray(), true, deferTreeHash: true);
}

public sealed partial class SnapshotStore
{
    private static ReadOnlySpan<byte> Magic => "FFGEN\x02"u8;
    private sealed record LegacyRevision(GenerationId Id, GenerationId? Parent, int Depth, UsnCursor? Cursor,
        Guid? RootId, string PolicyVersion, Item[] Updates, string[] Removed);

    private string ManifestPath(GenerationId id) => Path.Combine(Generation(id), "manifest.bin");
    private string ExpiredPath(GenerationId id) => Path.Combine(Generation(id), "data.reclaimed");
    private string CutPath(GenerationId id) => Path.Combine(Generation(id), "history.cut");
    internal Revision ReadRevision(GenerationId id) => ReadManifest(id, false, out _);
    private static byte[] VerifyManifest(Stream stream, bool upgrading, out bool legacy)
    {
        Span<byte> header = stackalloc byte[6], expected = stackalloc byte[32];
        stream.ReadExactly(header);
        stream.ReadExactly(expected);
        legacy = upgrading && header.SequenceEqual("FFGEN\x01"u8);
        if (!legacy && !header.SequenceEqual(Magic)) throw new InvalidDataException("Invalid checkpoint header or checksum.");
        byte[] digest = SHA256.HashData(stream);
        if (!digest.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Invalid checkpoint header or checksum.");
        return digest;
    }

    private Revision ReadManifest(GenerationId id, bool upgrading, out bool legacy, List<ManifestStamp>? proof = null)
    {
        string path = ManifestPath(id);
        ReFS.NoLinks(path);
        using var stream = File.OpenRead(path);
        var digest = VerifyManifest(stream, upgrading, out legacy);
        proof?.Add(new(id, digest));
        // Every caller (including a delta loading its storage root) has just verified the file on disk.
        // Use one snapshot of the cache so a concurrent replacement cannot mix a revision and a digest.
        var seed = upgrading ? null : readView;
        Revision? r;
        if (seed?.Tip is { } cached && cached.Id == id && digest.AsSpan().SequenceEqual(seed.Chain[0].Digest))
            r = cached;
        else
        {
            stream.Position = 38;
            using var data = new BrotliStream(stream, CompressionMode.Decompress);
            if (legacy)
            {
                var old = JsonSerializer.Deserialize<LegacyRevision>(data) ?? throw new InvalidDataException(path);
                r = new(old.Id, old.Parent, old.Depth, old.Cursor, old.RootId, old.PolicyVersion, old.Updates, old.Removed,
                    old.Parent is { } p ? [p] : [], File.GetLastWriteTimeUtc(path), old.Parent == null);
            }
            else r = JsonSerializer.Deserialize<Revision>(data);
        }
        if (r == null || r.Id != id || r.Depth < 0 || (r.Depth == 0) != (r.StorageParent == null) ||
            r.StorageParent == id || r.Updates == null || r.Removed == null || r.CreatedUtc.Kind != DateTimeKind.Utc ||
            r.LogicalParents is null or { Length: > 2 } || r.LogicalParents.Contains(id) ||
            (r.LogicalParents.Length == 2 && r.LogicalParents[0] == r.LogicalParents[1]) ||
            (r.HistoryTruncated && r.LogicalParents.Length != 0))
            throw new InvalidDataException("Invalid generation chain.");
        foreach (var parent in r.LogicalParents) _ = parent.Key;
        // Optional audit metadata is validated before the revision is handed out, so a foreign or damaged
        // manifest fails closed here rather than surfacing a half-trusted record to every reader.
        _ = CommitMetadata.Stored(r.Commit);
        return r;
    }

    internal static void ValidateItem(Item item)
    {
        if (!Enum.IsDefined(item.Policy) || item.Policy == EntryPolicy.Exclude || item.Path != ReFS.CheckedRelative(item.Path) ||
            (item.Entry.Kind == EntryKind.File) != item.Owner.HasValue) throw new InvalidDataException("Malformed stored item.");
        if (item.Owner is { } owner) _ = owner.Key;
        if (item.OwnerPath != null && (!item.Owner.HasValue || item.OwnerPath != ReFS.CheckedRelative(item.OwnerPath)))
            throw new InvalidDataException("Invalid owner path.");
    }

    internal DirectoryIndex Load(GenerationId id) => LoadIndex(id, requireAvailable: false, out _);
    private DirectoryIndex LoadIndex(GenerationId id, bool requireAvailable, out Revision tip, List<ManifestStamp>? proof = null)
    {
        using var meter = Measure(StorePhase.LoadIndex);
        if (requireAvailable) EnsureAvailable(id);
        tip = ReadManifest(id, false, out _, proof);
        return ReplayIndex(tip, proof);
    }

    private DirectoryIndex ReplayIndex(Revision tip, List<ManifestStamp>? proof)
    {
        var chain = new Stack<Revision>();
        var r = tip;
        while (true)
        {
            if (chain.TryPeek(out var child) && child.Depth != r.Depth + 1) throw new InvalidDataException("Broken generation chain.");
            chain.Push(r);
            if (r.StorageParent is not { } parent) break;
            r = ReadManifest(parent, false, out _, proof);
        }
        var index = new DirectoryIndex(chain.Peek().Updates.Length);
        foreach (var part in chain)
        {
            if (part.Fork is { ParentIds: { } ids } fork && (part.StorageParent == null || !index.BindIdentities(ids, fork.RootId)))
                throw new InvalidDataException("Invalid fork identity vector.");
            foreach (string path in part.Removed) index.Set(ReFS.CheckedRelative(path), null);
            // Remove every old identity before rebinding swaps, moves and same-name replacements.
            if (part.StorageParent != null)
                foreach (var item in part.Updates) index.Set(ReFS.CheckedRelative(item.Path), null);
            foreach (var item in part.Updates)
            {
                ValidateItem(item);
                index.Set(item.Path, item);
            }
        }
        _ = index.Tree(); // Validates parent kinds, relative paths, hash fields and internal links.
        return index;
    }
    internal string Source(Item item) => Path.Combine(Generation(item.Owner!.Value), "files", ReFS.CheckedRelative(item.SourcePath));
    public TreeManifest Manifest(GenerationId id)
    {
        using var access = Enter();
        return ReadSnapshot(id, default).Tree;
    }
    public void ExportJsonLines(GenerationId id, Stream destination)
    {
        using var access = Enter();
        foreach (var item in Load(id).Items.Values.OrderBy(x => x.Path, StringComparer.Ordinal))
        {
            JsonSerializer.Serialize(destination, item);
            destination.WriteByte((byte)'\n');
        }
    }
    /// <summary>Visit an immutable snapshot with one index load. The stream is valid only during the callback.</summary>
    public void VisitFiles(GenerationId id, Action<TreeEntry, Stream> visit, Func<TreeEntry, bool>? include = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visit);
        using var access = Enter(ct);
        var items = ReadItems(id, ct);
        foreach (var item in items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Kind != EntryKind.File || include?.Invoke(item.Entry) == false) continue;
            string file = Source(item);
            ReFS.NoLinks(file);
            using var input = File.OpenRead(file);
            visit(item.Entry, input);
        }
    }
    public Stream OpenRead(GenerationId id, string path)
    {
        using var access = Enter();
        EnsureAvailable(id);
        if (ReadOne(id, ReFS.CheckedRelative(path), default) is not { Entry.Kind: EntryKind.File } item)
            throw new FileNotFoundException(path);
        string file = Source(item);
        ReFS.NoLinks(file);
        return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    // Staging keeps partial generations invisible. Only explicit history truncation rewrites a published v2 manifest.
    private byte[] Save(Revision revision, string root, CancellationToken ct, ParallelCapture? parallel)
    {
        // Aliases in this generation name the canonical file via OwnerPath. Write it exactly once.
        var files = revision.Updates.Where(i => i.Owner == revision.Id && i.OwnerPath == null && parallel?.Prepared(i) != true).ToArray();
        int workers = Options.CloneOptions.MaxParallelism;
        bool overlap = files.Length >= HashBatchSize && workers >= 4;
        return Stage(revision.Id, stage =>
        {
            using var meter = parallel?.PreparedPath != null && files.Length == 0 ? null : Measure(StorePhase.Save);
            if (files.Length == 0) return revision;

            SaveFiles(root, stage, files, overlap ? workers - 1 : workers, meter, ct);
            return revision;
        }, ct, parallel, overlap ? revision : null) ?? throw new InvalidOperationException("Checkpoint did not produce a manifest.");
    }

    private void SaveFiles(string root, string stage, Item[] files, int workers, PhaseMeter? meter, CancellationToken ct)
    {
        // Only this operation can populate the new private staging tree. Sorted siblings normally share a parent.
        string destination = Path.Combine(stage, "files");
        string? lastParent = null;
        foreach (var item in files)
        {
            ct.ThrowIfCancellationRequested();
            string relative = ReFS.CheckedRelative(item.Path);
            string parent = Path.GetDirectoryName(relative)!;
            if (parent == lastParent) continue;
            ReFS.PrivateDirectory(Path.Combine(destination, parent));
            lastParent = parent;
        }
        var options = FileOptions;
        uint cluster = ReFS.ClusterForTree(root, destination, options.Mode);
        if (files.Length == 1 || workers == 1)
        {
            using var copier = new ReFS.ManifestCopyWorker(cluster, options);
            var worker = meter == null ? null : new FileMeter();
            try { foreach (var item in files) SaveFile(root, destination, item, copier, worker, ct); }
            finally { meter?.AddWorker(worker!); }
            return;
        }
        try
        {
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers },
                () => (Copier: new ReFS.ManifestCopyWorker(cluster, options), Meter: meter == null ? null : new FileMeter()),
                (item, _, worker) =>
                {
                    SaveFile(root, destination, item, worker.Copier, worker.Meter, ct);
                    return worker;
                }, worker =>
                {
                    worker.Copier.Dispose();
                    meter?.AddWorker(worker.Meter!);
                });
        }
        catch (AggregateException error) when (error.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
        }
    }

    private const int SmallHashLimit = 64 * 1024;
    private static int HashBufferSize(long length) => OperatingSystem.IsWindows() && length >= 8L * 1024 * 1024
        ? 1024 * 1024 : 128 * 1024;

    private static void SaveFile(string root, string destination, Item item, ReFS.ManifestCopyWorker copier,
        FileMeter? meter, CancellationToken ct)
    {
        if (CopyAndHash(root, destination, item, copier, meter, ct) != item.Entry.Sha256)
            throw new IOException("File changed during checkpoint: " + item.Path);
    }

    private static string CopyAndHash(string root, string destination, Item item, ReFS.ManifestCopyWorker copier,
        FileMeter? meter, CancellationToken ct, bool readAhead = true)
    {
        ct.ThrowIfCancellationRequested();
        string source = Path.Combine(root, item.Path);
        string dest = Path.Combine(destination, item.Path);
        long start = meter == null ? 0 : Stopwatch.GetTimestamp();
        if (!OperatingSystem.IsWindows()) ReFS.NoLinks(source); // StageWindows opens without redirects.
        using var handle = OperatingSystem.IsWindows() ? Native.CreateNewWrite(Native.LongPath(dest), readBack: true) : null;
        var report = handle == null ? copier.Copy(source, dest, item.Entry, item.Attributes, ct)
            : copier.StageWindows(source, handle, item.Entry, item.Attributes, ct);
        meter?.Copied(start, report);

        // Read the actual staged data, including cloned ranges. Windows retains exclusive access through sealing.
        long hashStart = meter == null ? 0 : Stopwatch.GetTimestamp();
        if (handle != null) Native.SeekBegin(handle, 0);
        using var data = handle == null ? new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.Read, 1)
            : item.Entry.Length is >= 0 and < SmallHashLimit ? null : new FileStream(handle, FileAccess.Read, 1);
        long bytes = item.Entry.Length;
        string digest = data == null ? ReFS.HashSmallPayload(handle!, (int)bytes, ct)
            : ReFS.HashFile(data, ct, out bytes, HashBufferSize(item.Entry.Length), readAhead);
        meter?.Hashed(hashStart, bytes);
        if (bytes != item.Entry.Length)
            throw new IOException("File changed during checkpoint: " + item.Path);
        if (handle != null)
        {
            var flags = (File.GetAttributes(handle) & ~FileAttributes.Normal) | FileAttributes.ReadOnly;
            Native.SetLastWriteTime(handle, new DateTime(item.Entry.LastWriteUtcTicks, DateTimeKind.Utc).ToFileTimeUtc(), flags);
        }
        else File.SetAttributes(dest, File.GetAttributes(dest) | FileAttributes.ReadOnly);
        return digest;
    }

    private byte[]? Stage(GenerationId id, Func<string, Revision?> build, CancellationToken ct,
        ParallelCapture? parallel = null, Revision? ready = null)
    {
        string path = Generation(id), stage = path + ".building";
        ReFS.NoLinks(Path.GetDirectoryName(stage)!);
        if (parallel?.TakeStage(stage) != true) Native.NewDirectory(stage);
        try
        {
            string manifest = Path.Combine(stage, "manifest.bin");
            byte[]? digest = null;
            TimeSpan encoding = default;
            Revision? revision;
            if (ready == null)
            {
                revision = build(stage);
                if (revision == null) return null;
            }
            else
            {
                // All source digests are known. Encode the frozen revision alongside copy + readback,
                // in the same private tree. Both writers must drain before either rename or cleanup.
                revision = ready;
                try
                {
                    Parallel.Invoke(new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 },
                        () => build(stage), () =>
                        {
                            long start = Stopwatch.GetTimestamp();
                            digest = WriteManifest(manifest, ready);
                            encoding = Stopwatch.GetElapsedTime(start);
                        });
                }
                catch (AggregateException error) when (error.InnerExceptions.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
                }
            }
            ct.ThrowIfCancellationRequested();
            using var meter = Measure(StorePhase.PublishManifest);
            if (meter != null) meter.PriorWork = encoding;
            digest ??= WriteManifest(manifest, revision);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, path);
            return digest;
        }
        finally { if (Directory.Exists(stage)) ReFS.DeleteDirectory(stage); }
    }
    internal CloneOptions FileOptions => new()
    {
        Mode = Options.CloneOptions.Mode, SmallFileBytes = Options.CloneOptions.SmallFileBytes,
        CopyBufferBytes = Options.CloneOptions.CopyBufferBytes, PreserveTimestamps = true
    };
    internal static Guid? Identity(string path) => OperatingSystem.IsWindows() ? Native.FileIdentity(path) : null;
}
