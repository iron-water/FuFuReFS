namespace FuFuReFS.Store;

/// <summary>Opt-in split between the synchronous skeleton and the bounded background copy batches.</summary>
public sealed record DeferredForkOptions
{
    /// <summary>Workspace-relative files or subtrees guaranteed complete before the fork returns.</summary>
    public IReadOnlyList<string> InitialPaths { get; init; } = [];
    public int BatchSize { get; init; } = 256;
}

public sealed class IncompleteForkException(string root) : IOException(
    $"The fork at {root} did not finish. DetachIncompleteFork preserves local files. DiscardIncompleteFork deletes them.");

public sealed partial class SnapshotStore
{
    public Workspace ForkDeferred(string branch, string destination, DeferredForkOptions? options = null, CancellationToken ct = default)
    {
        using var guard = Enter(ct);
        return ForkDeferred(Head(branch), destination, options, ct);
    }

    /// <summary>Returns after directories, links and the requested hot paths are present. Use EnsureMaterializedAsync
    /// before file access and GetExecutionRootAsync before starting any external process.</summary>
    public Workspace ForkDeferred(GenerationId id, string destination, DeferredForkOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1);
        var hot = options.InitialPaths.Select(ReFS.CheckedRelative).ToHashSet(ReFS.PathComparer);
        using var guard = Enter(ct);
        string root = CheckRoot(destination);
        ReFS.NoLinks(Path.GetDirectoryName(root) ?? throw new IOException("Cannot fork a volume root."));
        string state = WorkspaceFile(root, ".json");
        var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        bool created = false, registered = false;
        try
        {
            if (File.Exists(state)) throw new IOException("Already attached. Use OpenWorkspace instead.");
            if (!File.Exists(ManifestPath(id))) throw new FileNotFoundException("The snapshot was removed.", ManifestPath(id));
            var (revision, index) = AcquireIndex(id, forFork: true, ct);
            Native.NewDirectory(root);
            created = true;
            var binding = new Binding(root, true, id, id, Identity(root));
            Write(state, binding with { Incomplete = true }, false);
            registered = true;
            var first = new DirectoryIndex();
            var rest = new List<Item>();
            // An initial path may pass through a link or contain one whose target lies outside the selection.
            // Match Require's conservative barrier without following any links on disk.
            bool completeTree = false;
            var hotParents = new HashSet<string>(ReFS.PathComparer);
            foreach (var path in hot)
                for (var p = Path.GetDirectoryName(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    hotParents.Add(p);
            bool Selected(string relative)
            {
                if (hot.Count == 0) return false;
                for (string? p = relative; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                    if (hot.Contains(p)) return true;
                return false;
            }
            foreach (var item in index.Items.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (PolicyOf(item.Path) == EntryPolicy.Exclude) continue;
                if (!completeTree && hot.Count > 0 && item.Entry.Kind is not (EntryKind.File or EntryKind.Directory))
                    completeTree = Selected(item.Path) || hotParents.Contains(item.Path);
                if (item.Entry.Kind != EntryKind.File || completeTree || Selected(item.Path)) first.Set(item.Path, item);
                else rest.Add(item);
            }
            if (completeTree)
            {
                foreach (var item in rest) first.Set(item.Path, item);
                rest.Clear();
            }
            var tracking = ForkBaseline.Begin(root, revision, index, Options);
            Apply(root, new(), first, ct, tracking: tracking);
            ct.ThrowIfCancellationRequested();
            var ws = new Workspace(this, binding, lease);
            ws.StartFill(revision, index, rest, options.BatchSize, ct, tracking);
            return ws;
        }
        catch
        {
            try
            {
                if (created && Directory.Exists(root)) ReFS.DeleteDirectory(root);
                if (registered) File.Delete(state);
            }
            finally { lease.Dispose(); }
            throw;
        }
    }

    /// <summary>Release an abandoned binding without deleting the directory. Local edits and partial files remain for inspection.</summary>
    public bool DetachIncompleteFork(string directory, CancellationToken ct = default) => ReleaseIncomplete(directory, false, ct);

    /// <summary>Explicit recovery after cancellation or a crash. This deletes the incomplete fork including user edits.
    /// Completed workspaces, attached directories and live leases are never accepted.</summary>
    public bool DiscardIncompleteFork(string directory, CancellationToken ct = default) => ReleaseIncomplete(directory, true, ct);

    private bool ReleaseIncomplete(string directory, bool delete, CancellationToken ct)
    {
        using var guard = Enter(ct);
        var root = CheckRoot(directory);
        using var lease = AtomicFiles.Lock(WorkspaceFile(root, ".lease"), ct);
        string state = WorkspaceFile(root, ".json");
        if (!File.Exists(state)) return false;
        var binding = Read<Binding>(state);
        if (!binding.Owned || !binding.Incomplete || !ReFS.PathComparer.Equals(binding.Root, root)) return false;
        if (delete && Directory.Exists(root))
        {
            ReFS.NoLinks(root);
            if (Identity(root) != binding.Identity) throw new IOException("Incomplete workspace directory replaced.");
            ReFS.DeleteDirectory(root, cancellationToken: ct);
        }
        File.Delete(state);
        return true;
    }
}

public sealed partial class Workspace
{
    private BackgroundFill? fill;
    internal void StartFill(Revision basis, DirectoryIndex contents, List<Item> items, int batchSize, CancellationToken ct, ForkBaseline? tracking)
    {
        // Background readers finish before any checkpoint can take ownership of this index.
        revision = basis;
        index = contents;
        fill = new BackgroundFill(Store, binding, contents, items, batchSize, ct, tracking);
    }

    public bool IsMaterialized
    {
        get { lock (Gate) return lease != null && (fill == null || fill.Completion.IsCompletedSuccessfully); }
    }
    public int PendingFiles => fill?.Remaining ?? 0;

    /// <summary>Prioritize a file or subtree. A link may point elsewhere in the tree, so it waits for the full fork.</summary>
    public Task EnsureMaterializedAsync(string relativePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ReFS.CheckedRelative(relativePath);
        lock (Gate)
        {
            CheckIdentity();
            return fill?.Require(path, ct) ?? Task.CompletedTask;
        }
    }

    /// <summary>Cancelling a wait does not cancel the background operation.</summary>
    public Task WaitForReadyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            CheckIdentity();
            return fill?.Completion.WaitAsync(ct) ?? Task.CompletedTask;
        }
    }

    public async ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
    {
        await WaitForReadyAsync(ct).ConfigureAwait(false);
        lock (Gate) { CheckIdentity(); return Root; }
    }

    // One coordinator owns the copy order. Apply parallelizes a bounded batch, including rotation accounting.
    // A batch becomes readable only after every file is closed and all attributes are set.
    private sealed class BackgroundFill
    {
        private readonly object sync = new();
        private DirectoryIndex? source;
        private readonly HashSet<string> pending;
        private readonly Queue<string> priority = new();
        private readonly HashSet<string> requested = new(ReFS.PathComparer);
        private TaskCompletionSource progress = Signal();
        private readonly CancellationTokenSource lifetime;
        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<Binding> Completion { get; }
        internal int Remaining { get { lock (sync) return pending.Count; } }

        internal BackgroundFill(SnapshotStore store, Binding binding, DirectoryIndex index, List<Item> items, int batchSize, CancellationToken ct, ForkBaseline? tracking)
        {
            source = index;
            pending = items.Select(x => x.Path).ToHashSet(ReFS.PathComparer);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Completion = Task.Run(() => Run(store, binding, items, batchSize, lifetime.Token, tracking));
        }

        private Binding Run(SnapshotStore store, Binding binding, List<Item> items, int size, CancellationToken ct, ForkBaseline? tracking)
        {
            try
            {
                int offset = 0;
                // The incomplete binding pins all sources between batches, so GC can run while the queue is idle.
                // Persist reservations once per owner, outside the priority queue's lock.
                Dictionary<string, string>? reservations = null;
                if (items.Count > size)
                {
                    using var access = store.Enter(ct);
                    VerifyRoot(binding);
                    reservations = store.ReserveCopies(items, ReFS.ClusterForTree(store.Root, binding.Root, store.FileOptions.Mode), ct);
                }
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = new DirectoryIndex();
                    lock (sync)
                    {
                        if (pending.Count == 0) break;
                        while (batch.FileCount < size && priority.TryDequeue(out var path))
                            if (pending.Contains(path)) batch.Set(path, source!.Items[path]);
                        // Wake the first requesting tool without padding its batch with unrelated files.
                        bool urgent = batch.FileCount != 0;
                        while (!urgent && batch.FileCount < size && offset < items.Count)
                        {
                            var next = items[offset++];
                            if (pending.Contains(next.Path) && !batch.Items.ContainsKey(next.Path)) batch.Set(next.Path, next);
                        }
                    }
                    if (batch.FileCount == 0) throw new InvalidDataException("Deferred copy queue lost a pending entry.");
                    using (store.Enter(ct))
                    {
                        VerifyRoot(binding);
                        try { store.Apply(binding.Root, new(), batch, ct, reservations, tracking: tracking); }
                        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is IOException or UnauthorizedAccessException))
                        {
                            throw new IOException("Deferred copy failed. Existing paths were not overwritten.", ex);
                        }
                    }
                    lock (sync)
                    {
                        foreach (var path in batch.Items.Keys) { pending.Remove(path); requested.Remove(path); }
                        progress.TrySetResult();
                        progress = Signal();
                    }
                }
                using (store.Enter(ct))
                {
                    VerifyRoot(binding);
                    ct.ThrowIfCancellationRequested();
                    binding = store.FinishFork(binding, tracking, ct, out _, bindNow: false);
                    ct.ThrowIfCancellationRequested();
                    SnapshotStore.Write(store.WorkspaceFile(binding.Root, ".json"), binding);
                    return binding;
                }
            }
            finally
            {
                lock (sync)
                {
                    source = null;
                    priority.Clear(); requested.Clear();
                    if (pending.Count == 0) pending.TrimExcess();
                    requested.TrimExcess(); priority.TrimExcess();
                    progress.TrySetResult();
                }
            }
        }

        private static void VerifyRoot(Binding binding)
        {
            ReFS.NoLinks(binding.Root);
            if (SnapshotStore.Identity(binding.Root) != binding.Identity) throw new IOException("Workspace directory replaced during fill.");
        }

        internal async Task Require(string relative, CancellationToken ct)
        {
            var wanted = new Queue<string>();
            bool waitAll = false;
            lock (sync)
            {
                if (source == null) waitAll = true;
                else
                {
                    for (string? p = relative; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                        if (source.Items.TryGetValue(p, out var part) && part.Entry.Kind is not (EntryKind.Directory or EntryKind.File)) waitAll = true;
                    var stack = new Stack<string>();
                    stack.Push(relative);
                    while (!waitAll && stack.TryPop(out var path))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (pending.Contains(path))
                        {
                            wanted.Enqueue(path);
                            if (requested.Add(path)) priority.Enqueue(path);
                        }
                        if (source.Children.TryGetValue(path, out var children))
                            foreach (var child in children)
                            {
                                if (source.Items[child].Entry.Kind is not (EntryKind.Directory or EntryKind.File)) { waitAll = true; break; }
                                stack.Push(child);
                            }
                    }
                }
            }
            while (!waitAll)
            {
                Task tick;
                lock (sync)
                {
                    if (source == null) break;
                    while (wanted.TryPeek(out var first) && !pending.Contains(first)) wanted.Dequeue();
                    if (wanted.Count == 0) return;
                    tick = progress.Task;
                }
                await tick.WaitAsync(ct).ConfigureAwait(false);
            }
            await Completion.WaitAsync(ct).ConfigureAwait(false);
        }

        internal void Release()
        {
            Drain();
            lifetime.Dispose();
        }

        internal void CancelAndDrain()
        {
            lifetime.Cancel();
            Drain();
        }
        internal void Drain()
        {
            // Destruction must also work for a failed or cancelled fill. The persisted marker remains on failure.
            try { Completion.GetAwaiter().GetResult(); }
            catch (Exception) when (Completion.IsCanceled || Completion.IsFaulted) { }
        }
    }
}
