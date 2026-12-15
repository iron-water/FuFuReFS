namespace FuFuReFS.Store;


public sealed partial class WarmLease
{
    private readonly WarmPool pool;
    private readonly Binding initial;

    /// <summary>
    /// Consume this lease and discard local changes. Only for trusted callers after every writer and handle has exited.
    /// Returns false if the directory was discarded instead of reused. Use AutoRefill=false to reserve room.
    /// Dispose alone never returns a directory. This is not an isolation boundary for untrusted processes.
    /// </summary>
    public bool ReturnForReuse(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var current = Interlocked.Exchange(ref workspace, null) ?? throw new ObjectDisposedException(nameof(WarmLease));
        using (current) return pool.Return(current, initial, ct);
    }
}

public sealed partial class Workspace
{
    internal Binding InitialBinding => binding;

    internal void MoveToPool(string target, CancellationToken ct)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            if (!binding.Owned || binding.Identity == null) throw new IOException("Cannot recycle this directory.");
            Directory.Move(Root, target);
            try { File.Delete(Store.WorkspaceFile(Root, ".json")); }
            catch { Directory.Move(target, Root); throw; }
            Dispose();
        }
    }
}

public sealed partial class WarmPool
{
    internal bool Return(Workspace workspace, Binding initial, CancellationToken ct)
    {
        Enter();
        try
        {
            if (poolRoot == null || initial.ForkSeed == null || MissingSlots() < 1 || !TryEnterBuildSlot())
            {
                workspace.Destroy(ct);
                return false;
            }
            var path = Path.Combine(poolRoot, "entry-" + Guid.NewGuid().ToString("N"));
            bool moved = false, retained = false;
            try
            {
                EnsureRealDirectory(poolRoot);
                workspace.MoveToPool(path, ct);
                moved = true;
                using var linked = LinkCancellation(ct, out var token);
                var reset = ResetReturned(initial, path, token);
                if (reset == null) return false;
                var result = RollForward(reset.Value, token);
                token.ThrowIfCancellationRequested();
                if (result.Outcome != RollOutcome.Rolled || store.Head(branch) != result.Entry.Baseline) return false;
                lock (gate)
                {
                    if (disposed != 0 || ready.Count + advancing >= options.Capacity) return false;
                    ready.Enqueue(result.Entry);
                    if (result.Entry.Baseline != initial.Current) Interlocked.Increment(ref advanced);
                    retained = true;
                    return true;
                }
            }
            catch (Exception e) when (IsAdvanceFailure(e) || ReFS.JournalUnavailable(e))
            {
                if (!moved) workspace.Destroy(ct);
                return false;
            }
            finally
            {
                ReleaseBuildSlot();
                if (moved && !retained)
                {
                    EnsureRealDirectory(path);
                    if (SnapshotStore.Identity(path) != initial.Identity) throw new IOException("Returned workspace was replaced.");
                    ReFS.DeleteDirectory(path);
                    Interlocked.Increment(ref evicted);
                }
            }
        }
        finally { Exit(); }
    }

    // Only reuse a proven fork whose namespace has stayed intact. Unsupported USN reasons,
    // including alternate streams, hard links and security changes, force disposal.
    private WarmEntry? ResetReturned(Binding initial, string path, CancellationToken ct)
    {
        using var access = store.Enter(ct);
        if (initial.Identity is not Guid root || SnapshotStore.Identity(path) != root) return null;
        var (basis, index) = store.AcquireIndex(initial.Current, forFork: true, ct);
        var bound = ForkBaseline.Restore(initial, basis, index, store.Options.PolicyVersion);
        if (index.PendingIds == null || bound.Cursor is not UsnCursor cursor || index.Ambiguous ||
            index.Items.Values.Any(i => i.Entry.Kind is not (EntryKind.File or EntryKind.Directory))) return null;
        // The frozen cursor starts where this tree was verified. Later records must belong to another directory, or be
        // content and attribute changes of an indexed file: a new, removed, renamed or linked entry is unexplained.
        var replace = new DirectoryIndex();
        using var journal = new ChangeJournal(path);
        journal.Read(cursor, (change, _) =>
        {
            const uint close = 0x80000000, rename = 0x3000, basic = 0x8000, content = 7;
            if (change.FileId == root)
            {
                if ((change.Reason & ~(rename | close)) != 0) throw new InvalidDataException("Root metadata changed.");
                return;
            }
            if (!index.Names.TryGetValue(change.FileId, out var name))
            {
                if (change.ParentId == root || index.Names.ContainsKey(change.ParentId))
                    throw new InvalidDataException("Unknown workspace entry.");
                return;
            }
            var item = index.Items[name];
            if (item.Entry.Kind != EntryKind.File || (change.Reason & ~(content | basic | close)) != 0)
                throw new InvalidDataException("Unsupported workspace change.");
            replace.Set(name, item);
        }, ct);
        foreach (var item in replace.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.Combine(path, item.Path);
            ReFS.NoLinks(file);
            if (SnapshotStore.Identity(file) != item.Entry.FileId) return null;
            ReFS.DeleteSingleEntry(file, false);
        }
        if (replace.FileCount > 0) store.Apply(path, new(), replace, ct, privateCopy: true);
        var tracking = ForkBaseline.Begin(path, basis, index, store.Options);
        if (tracking == null) return null;
        // The identity vector was verified when this tree was adopted and the journal above explained every later
        // record, so unchanged files reuse their verified identity instead of walking the tree a second time. Adoption
        // still verifies the whole tree, including every identity, length and timestamp, before the entry is handed out.
        foreach (var item in index.Items.Values)
        {
            if (item.Entry.Kind != EntryKind.File || replace.Items.ContainsKey(item.Path)) continue;
            if (item.Entry.FileId is not Guid id) return null;
            tracking.Recycled(item.Path, id);
        }
        // Restored files are new directory entries: read their identity and content back from the live tree.
        foreach (var item in replace.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.Combine(path, item.Path);
            ReFS.NoLinks(file);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            if (Native.TryFileIdentity(input.SafeFileHandle) is not Guid id || id == Guid.Empty || id == root) return null;
            if (ReFS.HashFile(input, ct, out _) != item.Entry.Sha256) throw new InvalidDataException("Restored content mismatch.");
            tracking.Recycled(item.Path, id);
        }
        // With no files, Recycled was never called. The returned directory still needs strict adoption,
        // even when the generation only contains empty directories.
        if (index.FileCount == 0) tracking = tracking.Advance(path, basis, replace, ct);
        return new WarmEntry(path, initial.Current, index, tracking);
    }
}
