namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // A reopened handle can take the last verified index only for the exact immutable generation.
    private (Revision Revision, DirectoryIndex Index)? spare;
    private readonly object spareGate = new();
    internal void ReleaseIndex(Revision revision, DirectoryIndex index)
    {
        lock (spareGate) spare = (revision, index);
    }
    internal (Revision Revision, DirectoryIndex Index) AcquireIndex(GenerationId id)
    {
        lock (spareGate)
        {
            if (spare is { } value && value.Revision.Id == id) { spare = null; return value; }
        }
        var revision = ReadRevision(id);
        return (revision, Load(revision));
    }

    public Workspace Fork(string branch, string destination, CancellationToken ct = default) =>
        Connect(destination, branch, true, ct);
    public Workspace Fork(GenerationId generation, string destination, CancellationToken ct = default) =>
        Connect(destination, null, true, ct, generation);
    public Workspace Attach(string branch, string directory, CancellationToken ct = default) =>
        Connect(directory, branch, false, ct);
    public Workspace OpenWorkspace(string directory) => Connect(directory, null, false, default);

    internal DirectoryIndex PrepareFork(GenerationId id, string destination, CancellationToken ct)
    {
        using var access = Enter(ct);
        var path = CheckRoot(destination);
        ReFS.NoLinks(Path.GetDirectoryName(path)!);
        var target = LoadAvailable(id);
        Native.NewDirectory(path);
        try { Apply(path, new(), target, ct); return target; }
        catch { ReFS.DeleteDirectory(path); throw; }
    }

    internal Workspace AdoptPrepared(string branch, string destination, GenerationId expected, CancellationToken ct) =>
        Connect(destination, branch, false, ct, expected);

    private Workspace Connect(string directory, string? branch, bool fork, CancellationToken ct, GenerationId? prepared = null)
    {
        using var access = Enter(ct);
        string root = CheckRoot(directory);
        string state = WorkspaceFile(root, ".json");
        var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        bool created = false;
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
                    var target = LoadAvailable(id);
                    ReFS.NoLinks(Path.GetDirectoryName(root) ?? throw new IOException("Cannot fork a volume root."));
                    Native.NewDirectory(root);
                    created = true;
                    Apply(root, new(), target, ct);
                }
                ReFS.NoLinks(root);
                if (prepared != null && prepared != id) throw new IOException("Stale pool entry.");
                binding = new(root, fork || prepared != null, id, id, Identity(root));
                Write(state, binding, false);
            }
            return new(this, binding, lease);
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
    private void VerifyLive(string root, Item item, CancellationToken ct)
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
                    ReFS.HashFile(full, ct) != item.Entry.Sha256,
                _ => !link || ReFS.CaptureLink(root, item.Path, dir, item.Entry.FileId) != (item.Entry with { SnapshotOnly = false })
            })) throw new IOException("Workspace changed during update: " + item.Path);
    }

    // Each reservation persists an owner's rotation state. Share these reservations across deferred copy batches.
    internal Dictionary<string, string> ReserveCopies(IEnumerable<Item> files, uint cluster, CancellationToken ct)
    {
        var sources = new Dictionary<string, string>(ReFS.PathComparer);
        if (cluster == 0) return sources;
        long threshold = Math.Max((long)cluster, Options.CloneOptions.SmallFileBytes);
        foreach (var group in files.Where(i => i.Owner.HasValue && i.Entry.Length >= threshold).GroupBy(i => i.Owner!.Value))
        {
            ct.ThrowIfCancellationRequested();
            Rotation.Reserve(Generation(group.Key), group, sources, Options.RotateAfter, ct);
        }
        return sources;
    }

    internal int Apply(string root, DirectoryIndex before, DirectoryIndex after, CancellationToken ct,
        IReadOnlyDictionary<string, string>? reservations = null, bool privateCopy = false)
    {
        // Never recursively delete a directory during restore. An ignored or newly created child blocks removal.
        var remove = before.Items.Values.Where(i => !i.Same(after.Items.GetValueOrDefault(i.Path)) && PolicyOf(i.Path) != EntryPolicy.Exclude).ToArray();
        var add = after.Items.Values.Where(i => !i.Same(before.Items.GetValueOrDefault(i.Path)) && PolicyOf(i.Path) != EntryPolicy.Exclude).ToArray();
        var copies = add.Where(i => i.Owner.HasValue).ToArray();
        var options = FileOptions;
        uint cluster = copies.Length == 0 ? 0 : ReFS.ClusterForTree(Root, root, options.Mode);
        reservations ??= ReserveCopies(copies, cluster, ct);
        var sources = new Dictionary<string, string>(copies.Length, ReFS.PathComparer);
        foreach (var item in copies)
        {
            ct.ThrowIfCancellationRequested();
            string source = reservations.TryGetValue(item.Path, out var reserved) ? reserved : Source(item);
            ReFS.NoLinks(source);
            if (new FileInfo(source).Length != item.Entry.Length) throw new InvalidDataException("Invalid source: " + item.Path);
            sources.Add(item.Path, source);
        }
        // Validate every replacement before deleting any live content. A fork has no prior work at risk.
        if (!privateCopy && remove.Length > 0)
            foreach (var file in copies)
                if (ReFS.HashFile(sources[file.Path], ct) != file.Entry.Sha256)
                    throw new InvalidDataException("Corrupt generation file: " + file.Path);
        // Live workspaces need preflight validation before any deletion. A failed private warm copy is discarded.
        if (!privateCopy) foreach (var old in remove) VerifyLive(root, old, ct);
        foreach (var old in remove.OrderByDescending(i => i.Path.Length))
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(root, old.Path);
            if (old.Entry.Kind == EntryKind.Directory && after.Items.GetValueOrDefault(old.Path)?.Entry.Kind == EntryKind.Directory &&
                after.Items[old.Path].Path == old.Path) continue;
            VerifyLive(root, old, ct);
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
        Parallel.ForEach(copies,
            new ParallelOptions { MaxDegreeOfParallelism = Options.CloneOptions.MaxParallelism, CancellationToken = ct },
            () => new ReFS.ManifestCopyWorker(cluster, options), (i, _, worker) =>
            {
                string file = Path.Combine(root, i.Path);
                ReFS.NoLinks(Path.GetDirectoryName(file)!);
                worker.Copy(sources[i.Path], file, i.Entry, i.Attributes, ct);
                if (OperatingSystem.IsWindows()) File.SetAttributes(file, i.Attributes & PortableFlags);
                else if (i.Entry.Mode is { } mode) File.SetUnixFileMode(file, mode);
                return worker;
            }, worker => worker.Dispose());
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
        return add.Select(i => i.Path).Union(remove.Select(i => i.Path), ReFS.PathComparer).Count();
    }
}

/// <summary>One writer at a time. Pause all workspace writers until the operation completes.</summary>
public sealed partial class Workspace : IDisposable, IAsyncDisposable
{
    private Binding binding;
    private FileStream? lease;
    private DirectoryIndex? index;
    private Revision? revision;
    internal object Gate { get; } = new();
    internal SnapshotStore Store { get; }
    public string Root => binding.Root;
    public GenerationId Base => binding.Base;
    public GenerationId Current => binding.Current;
    internal Workspace(SnapshotStore store, Binding state, FileStream handle) => (Store, binding, lease) = (store, state, handle);
    internal void CheckOpen(CancellationToken ct = default)
    {
        CheckIdentity();
        if (fill != null) fill.Completion.WaitAsync(ct).GetAwaiter().GetResult();
    }
    private void CheckIdentity()
    {
        ObjectDisposedException.ThrowIf(lease == null, this);
        ReFS.NoLinks(Root);
        if (SnapshotStore.Identity(Root) != binding.Identity) throw new IOException("Workspace directory replaced.");
    }
    internal void Advance(GenerationId current, GenerationId? baseline = null)
    {
        var next = binding with { Current = current, Base = baseline ?? Base };
        SnapshotStore.Write(Store.WorkspaceFile(Root, ".json"), next);
        binding = next;
        if (revision?.Id != current) { index = null; revision = null; }
    }
    internal CaptureResult Capture(CancellationToken ct, GenerationId? mergedParent = null)
    {
        CheckOpen(ct);
        var (prior, old) = index != null && revision != null ? (revision, index) : Store.AcquireIndex(Current);
        index = null; // Do not retain mutations of an unpublished index after cancellation or failure.
        var result = Store.Capture(Root, prior, old, ct, mergedParent);
        ct.ThrowIfCancellationRequested();
        Advance(result.Report.Id);
        index = result.Index;
        revision = result.Revision;
        return result;
    }
    /// <summary>Returns changes including snapshot-only entries without writing a generation or advancing the cursor.</summary>
    public WorkspaceChanges InspectChanges(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            if (index == null || revision == null) (revision, index) = Store.AcquireIndex(Current);
            return Store.Inspect(Root, revision, index, ct);
        }
    }
    public Checkpoint Checkpoint(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            return Capture(ct).Report;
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
    public void Destroy(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            fill?.CancelAndDrain();
            using var access = Store.Enter(ct);
            // Attached roots belong to the caller. Destroy only their resume record.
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
