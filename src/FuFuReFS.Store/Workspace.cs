using System.Diagnostics;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // A reopened handle can take the last verified index only for the exact immutable generation.
    private (Revision Revision, DirectoryIndex Index, ManifestStamp[]? Proof)? spare;
    private readonly object spareGate = new();
    private readonly TaskScheduler? copyScheduler;
    internal void ReleaseIndex(Revision revision, DirectoryIndex index)
    {
        if (index.PendingIds != null) return;
        lock (spareGate) spare = (revision, index, null);
    }
    internal (Revision Revision, DirectoryIndex Index) AcquireIndex(GenerationId id, bool forFork = false, CancellationToken ct = default)
    {
        if (forFork) EnsureAvailable(id);
        var candidate = TakeSpare(id, forFork);
        if (candidate is { } cached && (!forFork || Matches(cached.Proof!, ct)))
        {
            if (forFork) _ = cached.Index.Tree();
            return (cached.Revision, cached.Index);
        }
        if (forFork && Options.ReadIndexCacheEntries > 0) return LoadForkIndex(id, ct);
        var index = LoadIndex(id, requireAvailable: false, out var revision);
        return (revision, index);
    }

    // Transfer exclusive ownership under the lock. Manifest verification and tree validation run outside it.
    private (Revision Revision, DirectoryIndex Index, ManifestStamp[]? Proof)? TakeSpare(GenerationId id, bool forFork)
    {
        lock (spareGate)
        {
            if (spare is { } value && value.Revision.Id == id && (!forFork || value.Proof != null))
            {
                spare = null;
                return value;
            }
            return null;
        }
    }

    public Workspace Fork(string branch, string destination, CancellationToken ct = default) =>
        reusePools.TryGetValue(branch, out var pool) ? pool.ForkReusable(destination, ct) : ForkDirect(branch, destination, ct);
    internal Workspace ForkDirect(string branch, string destination, CancellationToken ct) =>
        Connect(destination, branch, true, ct);
    public Workspace Fork(GenerationId generation, string destination, CancellationToken ct = default) =>
        Connect(destination, null, true, ct, generation);
    public Workspace Attach(string branch, string directory, CancellationToken ct = default) =>
        Connect(directory, branch, false, ct);
    public Workspace OpenWorkspace(string directory) => Connect(directory, null, false, default);

    internal DirectoryIndex PrepareFork(GenerationId id, string destination, CancellationToken ct, out ForkBaseline? tracking)
    {
        using var access = Enter(ct);
        var path = CheckRoot(destination);
        ReFS.NoLinks(Path.GetDirectoryName(path)!);
        var (basis, target) = AcquireIndex(id, forFork: true, ct);
        Native.NewDirectory(path);
        try
        {
            tracking = ForkBaseline.Begin(path, basis, target, Options);
            Apply(path, new(), target, ct, tracking: tracking);
            return target;
        }
        catch { ReFS.DeleteDirectory(path); throw; }
    }

    internal Workspace AdoptPrepared(string branch, string destination, GenerationId expected, ForkBaseline? tracking, CancellationToken ct,
        RecycleProof? recycled = null) => Connect(destination, branch, false, ct, expected, tracking, recycled);

    private Workspace Connect(string directory, string? branch, bool fork, CancellationToken ct, GenerationId? prepared = null,
        ForkBaseline? tracking = null, RecycleProof? recycled = null)
    {
        using var access = Enter(ct);
        string root = CheckRoot(directory);
        string state = WorkspaceFile(root, ".json");
        var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        bool created = false;
        (Revision Revision, DirectoryIndex Index)? loaded = null;
        try
        {
            Binding binding;
            if (branch == null && !fork)
            {
                ReFS.NoLinks(root);
                binding = Read<Binding>(state);
                if (binding.Incomplete) throw new IncompleteForkException(root);
                if (!ReFS.PathComparer.Equals(binding.Root, root) || Identity(root) != binding.Identity)
                    throw new IOException("Workspace root replaced.");
            }
            else
            {
                if (File.Exists(state)) throw new IOException("Already attached. Use OpenWorkspace instead.");
                if (!fork && !Directory.Exists(root)) throw new DirectoryNotFoundException(root);
                var id = branch == null ? prepared!.Value : Head(branch);
                if (fork)
                {
                    var (basis, target) = AcquireIndex(id, forFork: true, ct);
                    ReFS.NoLinks(Path.GetDirectoryName(root) ?? throw new IOException("Cannot fork a volume root."));
                    Native.NewDirectory(root);
                    created = true;
                    loaded = (basis, target);
                    tracking = ForkBaseline.Begin(root, basis, target, Options);
                    Apply(root, new(), target, ct, tracking: tracking, readAhead: Options.ForkReadAheadBytes);
                }
                ReFS.NoLinks(root);
                if (prepared != null && prepared != id) throw new IOException("Stale pool entry.");
                binding = new(root, fork || prepared != null, id, id, Identity(root));
                if (recycled != null) binding = BindRecycled(binding, recycled, ct);
                else
                {
                    binding = FinishFork(binding, tracking, ct, out var bound);
                    if (bound != null) loaded = (bound, tracking!.Index);
                }
                ct.ThrowIfCancellationRequested();
                WriteBinding(state, binding, overwrite: false);
            }
            return new(this, binding, lease, loaded, recycled);
        }
        catch
        {
            lease.Dispose();
            if (created) ReFS.DeleteDirectory(root);
            throw;
        }
    }

    // The current binding is a persistent resume point, distinct from the short-lived open lease.
    public void ForgetWorkspace(string directory, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        string root = CheckRoot(directory);
        using var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        var state = WorkspaceFile(root, ".json");
        if (File.Exists(state) && Read<Binding>(state).Incomplete) throw new IncompleteForkException(root);
        File.Delete(state);
    }

    private const FileAttributes PortableFlags = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
    private void VerifyLive(string root, Item item, CancellationToken ct, FileMeter? meter)
    {
        string full = Path.Combine(root, item.Path);
        ReFS.NoLinks(Path.GetDirectoryName(full)!);
        var attr = File.GetAttributes(full);
        bool link = attr.HasFlag(FileAttributes.ReparsePoint), dir = attr.HasFlag(FileAttributes.Directory);
        if ((item.Entry.FileId is Guid id && Identity(full) != id) ||
            (item.Entry.Kind switch
            {
                EntryKind.Directory => link || !dir,
                EntryKind.File => link || dir || File.GetLastWriteTimeUtc(full).Ticks != item.Entry.LastWriteUtcTicks ||
                    (meter?.Hash(full, ct) ?? ReFS.HashFile(full, ct)) != item.Entry.Sha256,
                _ => !link || ReFS.CaptureLink(root, item.Path, dir, item.Entry.FileId) != (item.Entry with { SnapshotOnly = false })
            })) throw new IOException("Workspace changed during update: " + item.Path);
    }

    private static bool TryReserveRead(ref long budget, long bytes)
    {
        long remaining = Volatile.Read(ref budget);
        while (remaining >= bytes)
        {
            long observed = Interlocked.CompareExchange(ref budget, remaining - bytes, remaining);
            if (observed == remaining) return true;
            remaining = observed;
        }
        return false;
    }

    // Each reservation persists an owner's rotation state. Share these reservations across deferred copy batches.
    internal Dictionary<string, string> ReserveCopies(IEnumerable<Item> files, uint cluster, CancellationToken ct)
    {
        var sources = new Dictionary<string, string>(ReFS.PathComparer);
        if (cluster == 0 || !OperatingSystem.IsWindows()) return sources;
        long threshold = Math.Max((long)cluster, Options.CloneOptions.SmallFileBytes);
        foreach (var group in files.Where(i => i.Owner.HasValue && i.Entry.Length >= threshold).GroupBy(i => i.Owner!.Value))
        {
            ct.ThrowIfCancellationRequested();
            Rotation.Reserve(Generation(group.Key), group, sources, Options.RotateAfter, ct);
        }
        return sources;
    }

    internal int Apply(string root, DirectoryIndex before, DirectoryIndex after, CancellationToken ct,
        IReadOnlyDictionary<string, string>? reservations = null, bool privateCopy = false, ForkBaseline? tracking = null,
        long readAhead = 0)
    {
        using var meter = Measure(StorePhase.Apply);
        // Never recursively delete a directory during restore. An ignored or newly created child blocks removal.
        var remove = before.Items.Values.Where(i => !i.Same(after.Items.GetValueOrDefault(i.Path)) && PolicyOf(i.Path) != EntryPolicy.Exclude).ToArray();
        var add = before.Items.Count == 0 && Options.Policy == null ? after.Items.Values.ToArray() :
            after.Items.Values.Where(i => !i.Same(before.Items.GetValueOrDefault(i.Path)) && PolicyOf(i.Path) != EntryPolicy.Exclude).ToArray();
        var copies = add.Where(i => i.Owner.HasValue).ToArray();
        var options = FileOptions;
        uint cluster = copies.Length == 0 ? 0 : ReFS.ClusterForTree(Root, root, options.Mode);
        using (Measure(StorePhase.ReserveCopies)) reservations ??= ReserveCopies(copies, cluster, ct);
        // Fresh forks can check each source in the copy worker. Restore must preflight before touching live data.
        bool streaming = before.Items.Count == 0 && OperatingSystem.IsWindows();
        string Resolve(Item item) => reservations.TryGetValue(item.Path, out var reserved) ? reserved : Source(item);
        if (!streaming)
        {
            using var preflight = Measure(StorePhase.Preflight);
            foreach (var item in copies)
            {
                ct.ThrowIfCancellationRequested();
                string source = Resolve(item);
                ReFS.NoLinks(source);
                var sourceInfo = new FileInfo(source);
                if (sourceInfo.Length != item.Entry.Length) throw new InvalidDataException("Invalid source: " + item.Path);
                if (!privateCopy && remove.Length > 0 && (meter?.Hash(source, ct) ?? ReFS.HashFile(source, ct)) != item.Entry.Sha256)
                    throw new InvalidDataException("Corrupt generation file: " + item.Path);
            }
        }
        // Live workspaces need preflight validation before any deletion. A failed private warm copy is discarded.
        if (!privateCopy) foreach (var old in remove) VerifyLive(root, old, ct, meter);
        foreach (var old in remove.OrderByDescending(i => i.Path.Length))
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(root, old.Path);
            if (old.Entry.Kind == EntryKind.Directory && after.Items.GetValueOrDefault(old.Path)?.Entry.Kind == EntryKind.Directory &&
                after.Items[old.Path].Path == old.Path) continue;
            VerifyLive(root, old, ct, meter);
            if (old.Entry.Kind == EntryKind.Directory) Directory.Delete(full);
            else ReFS.DeleteSingleEntry(full, old.Entry.Kind is EntryKind.DirectoryLink or EntryKind.Junction);
        }
        foreach (var item in add.Where(i => i.Entry.Kind == EntryKind.Directory).OrderBy(i => i.Path.Length))
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.Combine(root, item.Path);
            ReFS.NoLinks(Path.GetDirectoryName(full)!);
            if (before.Items.TryGetValue(item.Path, out var old) && old.Entry.Kind == EntryKind.Directory && old.Path == item.Path) continue;
            Native.NewDirectory(full);
        }
        try
        {
            using var copyPhase = Measure(StorePhase.CopyFiles);
            var reads = streaming ? PlanSmallReads(copies, cluster, meter, ct) : null;
            // Construct the extended prefix once per root. Each native open still walks the full path
            // and rejects redirections, even if another thread replaced a parent between files.
            var copyRoot = Native.LongPath(root);
            if (tracking != null && tracking.Index.FileCount > ForkBaseline.JournalBatch)
            {
                for (int at = 0; at < copies.Length;)
                {
                    int length = Math.Min(copies.Length - at, ForkBaseline.JournalBatch);
                    Copy(new ArraySegment<Item>(copies, at, length));
                    tracking.ObserveCopies(root, copies.AsSpan(at, length), ct);
                    at += length;
                }
            }
            else Copy(copies);

            void Copy(IEnumerable<Item> batch) => Parallel.ForEach(batch,
                new ParallelOptions { MaxDegreeOfParallelism = Options.CloneOptions.MaxParallelism,
                    TaskScheduler = copyScheduler ?? TaskScheduler.Default, CancellationToken = ct },
                () => (Copier: new ReFS.ManifestCopyWorker(cluster, options), Meter: meter == null ? null : new FileMeter(),
                    Owner: (GenerationId?)null, Prefix: string.Empty),
                (i, _, worker) =>
                {
                    string file = Path.Combine(copyRoot, i.Path);
                    long start = worker.Meter == null ? 0 : Stopwatch.GetTimestamp();
                    CloneReport report;
                    if (reads != null && reads.TryGetValue(new(i.Owner!.Value, i.SourcePath), out var read))
                        report = WriteShared(file, i, read, worker.Copier, tracking != null, ct);
                    else
                    {
                        // Cache only text, never handles or trust in a directory. Each open still rejects redirects.
                        if (!reservations.TryGetValue(i.Path, out var source))
                        {
                            if (worker.Owner != i.Owner)
                            {
                                worker.Prefix = Native.LongPath(Path.Combine(Generation(i.Owner!.Value), "files"));
                                worker.Owner = i.Owner;
                            }
                            source = Path.Combine(worker.Prefix, ReFS.CheckedRelative(i.SourcePath));
                        }
                        // Windows manifest copies check both paths as part of opening the files.
                        if (!OperatingSystem.IsWindows())
                        {
                            ReFS.NoLinks(source);
                            ReFS.NoLinks(Path.GetDirectoryName(file)!);
                        }
                        report = worker.Copier.Copy(source, file, i.Entry, i.Attributes, ct, tracking != null,
                            i.Attributes & PortableFlags);
                    }
                    tracking?.Copied(i.Path, worker.Copier.DestinationId, worker.Copier.SourceReadOnly);
                    worker.Meter?.Copied(start, report);
                    if (OperatingSystem.IsWindows() && report.ClonedBytes >= 8L * 1024 * 1024 && TryReserveRead(ref readAhead, i.Entry.Length))
                    {
                        // Read the newly created file, not its immutable source. Finish before handing it out.
                        worker.Copier.ReadAhead(file, i.Entry.Length, ct);
                        if (worker.Meter != null) worker.Meter.ReadAheadBytes += i.Entry.Length;
                    }
                    if (!OperatingSystem.IsWindows() && i.Entry.Mode is { } mode) File.SetUnixFileMode(file, mode);
                    return worker;
                }, worker =>
                {
                    worker.Copier.Dispose();
                    meter?.AddWorker(worker.Meter!);
                });
        }
        catch (AggregateException e) when (streaming && e.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
        }
        foreach (var i in add.Where(i => i.Entry.Kind is not (EntryKind.File or EntryKind.Directory)))
        {
            ct.ThrowIfCancellationRequested();
            ReFS.NoLinks(Path.GetDirectoryName(Path.Combine(root, i.Path))!);
            ReFS.RestoreLink(root, i.Entry);
        }
        if (OperatingSystem.IsWindows())
        {
            // Set these last because creating children can change a directory's archive flag.
            foreach (var dir in add.Where(i => i.Entry.Kind == EntryKind.Directory))
            {
                string path = Path.Combine(root, dir.Path);
                var flags = dir.Attributes & PortableFlags;
                if ((File.GetAttributes(path) & PortableFlags) != flags) File.SetAttributes(path, flags);
            }
        }
        return remove.Length == 0 ? add.Length : add.Length == 0 ? remove.Length :
            add.Select(i => i.Path).Union(remove.Select(i => i.Path), ReFS.PathComparer).Count();
    }
}

/// <summary>One writer at a time. Pause all workspace writers until the operation completes.</summary>
public sealed partial class Workspace : IDisposable, IAsyncDisposable
{
    private Binding binding;
    private FileStream? lease;
    private DirectoryIndex? index;
    private Revision? revision;
    private byte[]? checkpointDigest;
    internal object Gate { get; } = new();
    internal SnapshotStore Store { get; }
    public string Root => binding.Root;
    public GenerationId Base => binding.Base;
    public GenerationId Current => binding.Current;
    internal Workspace(SnapshotStore store, Binding state, FileStream handle, (Revision Revision, DirectoryIndex Index)? loaded = null,
        RecycleProof? recycled = null)
    {
        (Store, binding, lease) = (store, state, handle);
        if (recycled != null)
        {
            // The private directory and its already-bound index transfer together. No second decode,
            // ordinal sort or ID remap. The normal durable seed is still available on reopen.
            index = recycled.Index;
            revision = recycled.Basis;
        }
        else if (loaded is { } cached)
        {
            index = cached.Index;
            revision = cached.Revision; // synchronous forks bind before writing the recovery record
        }
    }

    private void EnsureIndex()
    {
        if (index != null && revision != null) return;
        (revision, index) = Store.AcquireIndex(Current);
        revision = ForkBaseline.Restore(binding, revision, index, Store.Options.PolicyVersion);
    }
    internal void CheckOpen(CancellationToken ct = default)
    {
        CheckIdentity();
        if (fill != null)
        {
            binding = fill.Completion.WaitAsync(ct).GetAwaiter().GetResult();
            fill.Release();
            fill = null;
            revision = ForkBaseline.Restore(binding, revision!, index!, Store.Options.PolicyVersion);
        }
    }
    private void CheckIdentity()
    {
        ObjectDisposedException.ThrowIf(lease == null, this);
        ReFS.NoLinks(Root);
        if (SnapshotStore.Identity(Root) != binding.Identity) throw new IOException("Workspace directory replaced.");
    }
    internal void Advance(GenerationId current, GenerationId? baseline = null)
    {
        var next = binding with { Current = current, Base = baseline ?? Base, ForkSeed = current == Current ? binding.ForkSeed : null,
            ForkJournalBytes = current == Current ? binding.ForkJournalBytes : 0 };
        SnapshotStore.Write(Store.WorkspaceFile(Root, ".json"), next);
        binding = next;
        if (revision?.Id != current) { index = null; revision = null; }
    }
    internal CaptureResult Capture(CancellationToken ct, GenerationId? mergedParent = null, CommitMetadata? metadata = null)
    {
        CheckOpen(ct);
        EnsureIndex();
        var old = index!;
        index = null; // Do not retain mutations of an unpublished index after cancellation or failure.
        if (recycleProof is { InheritsIdentities: true } proof && ReferenceEquals(old, proof.Index) &&
            revision!.Id == proof.Basis.Id) old.PendingIds = null;
        var result = Store.Capture(Root, revision!, old, ct, mergedParent, metadata);
        ct.ThrowIfCancellationRequested();
        var from = revision!.Fork?.Cursor ?? revision.Cursor;
        Advance(result.Report.Id);
        if (result.SimpleWindow && recycleProof != null && ReferenceEquals(result.Index, recycleProof.Index))
            recycleProof.NoteWindow(from, result.Revision.Fork?.Cursor ?? result.Revision.Cursor);
        index = result.Index;
        revision = result.Revision;
        if (recycleProof != null)
        {
            checkpointDigest = result.ManifestDigest;
            fullRewrite = result.SimpleWindow && index.FileCount >= 256 && result.Report.ChangedPaths >= index.FileCount
                ? result.Report.Id : null;
        }
        return result;
    }
    /// <summary>Returns changes including snapshot-only entries without writing a generation or advancing the cursor.</summary>
    public WorkspaceChanges InspectChanges(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            EnsureIndex();
            return Store.Inspect(Root, revision!, index!, ct);
        }
    }
    public Checkpoint Checkpoint(CancellationToken ct = default, CommitMetadata? metadata = null)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            return Capture(ct, null, metadata).Report;
        }
    }
    public Checkpoint Restore(GenerationId id, CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            var target = Store.LoadAvailable(id);
            var undo = Capture(ct);
            Store.PinInternal(undo.Revision.Id);
            Store.Apply(Root, undo.Index, target, ct);
            Advance(id);
            return undo.Report;
        }
    }
    public IReadOnlyList<TreeChange> Diff(GenerationId from, GenerationId to)
    {
        lock (Gate)
        {
            CheckOpen();
            using var access = Store.Enter();
            var a = Store.Load(from); var b = Store.Load(to);
            return a.Tree().Compare(b.Tree());
        }
    }
    public RefreshReport RefreshFrom(GenerationId newer, CancellationToken ct = default) => Store.Refresh(this, newer, ct);
    /// <summary>Synchronously retire this workspace. Only an explicitly reusable branch fork may
    /// park its repaired tree in its private pool. Attached roots always stay with the caller.</summary>
    public void Destroy(CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (recyclePool != null) Recycle(recyclePool, binding, ct);
            else DestroyPermanently(ct);
        }
    }

    internal void DestroyPermanently(CancellationToken ct)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            fill?.CancelAndDrain();
            using var access = Store.Enter(ct);
            if (binding.Owned) ReFS.DeleteDirectory(Root, cancellationToken: ct);
            File.Delete(Store.WorkspaceFile(Root, ".json"));
            Dispose();
        }
    }
    public void Dispose()
    {
        lock (Gate)
        {
            fill?.Release();
            fill = null;
            recycleProof?.Index.ForgetLease();
            recycleProof = null;
            recyclePool = null;
            if (index != null && revision != null) Store.ReleaseIndex(revision, index);
            lease?.Dispose(); lease = null; index = null; revision = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { if (fill is { } pending) await pending.Completion.ConfigureAwait(false); }
        finally { Dispose(); }
    }
}
