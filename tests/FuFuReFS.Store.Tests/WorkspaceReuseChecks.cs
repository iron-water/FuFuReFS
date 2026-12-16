using FuFuReFS;
using FuFuReFS.Store;

internal static class WorkspaceReuseChecks
{
    internal static void Run(string root, bool native)
    {
        Scope(Path.Combine(root, "scope"), native);
        Fixed(Path.Combine(root, "fixed"), native);
        if (!native) return;
        Primed(Path.Combine(root, "primed"));
        Frontier(Path.Combine(root, "frontier"));
        Windows(Path.Combine(root, "windows"));
        Namespace(Path.Combine(root, "namespace"));
        Advance(Path.Combine(root, "advance"));
        Inherit(Path.Combine(root, "inherit"));
        Reject(Path.Combine(root, "reject"));
        Interrupted(Path.Combine(root, "cancel"));
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new Exception("Workspace reuse: " + message);
        Console.WriteLine("PASS workspace reuse: " + message);
    }

    private static SnapshotStore Setup(string root, StoreOptions? options = null, int count = 32)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source", "sub")).FullName;
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(source, $"f{i}"), $"base-{i}");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), options);
        store.Initialize("main", Path.GetDirectoryName(source)!);
        return store;
    }

    private static void Scope(string root, bool native)
    {
        var store = Setup(root);
        var seed = store.Head("main");
        var dest = Path.Combine(root, "work");
        using var pool = store.EnableWorkspaceReuse("main");
        try { using var duplicate = store.EnableWorkspaceReuse("main"); throw new Exception("Duplicate registration accepted"); }
        catch (InvalidOperationException) { }
        using (var exact = store.Fork(seed, dest)) exact.Destroy();
        Check(pool.Snapshot() is { Built: 0, ColdRents: 0, Ready: 0 }, "no speculative builds; exact forks bypass registration");
        using (var first = store.Fork("main", dest))
        {
            try { first.Destroy(new CancellationToken(true)); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { }
            Check(Directory.Exists(dest) && first.Current == seed, "pre-cancelled destroy leaves the lease usable");
            first.Destroy();
        }
        Check(!Directory.Exists(dest) && pool.Snapshot().ColdRents == 1 && (!native || pool.ReadyCount == 1),
            "synchronous destroy frees the caller path");
        using (var reopenable = store.Fork("main", dest)) File.WriteAllText(Path.Combine(dest, "sub", "f0"), "local");
        Check(Directory.Exists(dest) && pool.ReadyCount == 0, "dispose alone never recycles a tree");
        using (var reopened = store.OpenWorkspace(dest))
        {
            var checkpoint = reopened.Checkpoint();
            Check(checkpoint.ChangedPaths == 1 && (!native || checkpoint is { Incremental: true, HashedFiles: 1 }),
                "reopen consumes the ordinary v2 resume record");
            reopened.Destroy();
        }
        Check(pool.ReadyCount == 0, "reopened workspaces are not armed");
        using var a = store.Fork("main", dest);
        using var b = store.Fork("main", Path.Combine(root, "second"));
        File.WriteAllText(Path.Combine(a.Root, "sub", "f0"), "private");
        Check(File.ReadAllText(Path.Combine(b.Root, "sub", "f0")) == "base-0", "overlapping leases are independent");
        Parallel.Invoke(() => a.Destroy(), () => b.Destroy());
        Check(pool.ReadyCount <= 1 && (!native || pool.ReadyCount == 1) && !Directory.Exists(b.Root) && !Directory.Exists(a.Root),
            "racing returns cannot overfill a single slot");
        using var outstanding = store.Fork("main", dest);
        long cold = pool.Snapshot().ColdRents;
        pool.Dispose();
        Check(Directory.Exists(dest), "ending the scope does not revoke a live workspace");
        outstanding.Destroy();
        using (var direct = store.Fork("main", dest)) direct.Destroy();
        Check(!Directory.Exists(dest) && pool.Snapshot().ColdRents == cold, "registration removed and outstanding destroy falls back");
    }

    private static void Fixed(string root, bool native)
    {
        using var cancel = new CancellationTokenSource();
        bool stop = false;
        var store = Setup(root, new() { Policy = p =>
        {
            if (stop) cancel.Cancel();
            return p == "private" ? EntryPolicy.Exclude : EntryPolicy.Track;
        }});
        string path = Path.Combine(root, "work"), file = Path.Combine(path, "sub", "f0");
        using var pool = store.EnableWorkspaceReuse("main");
        using (var exact = store.Fork(store.Head("main"), path))
        {
            try { using var bad = exact.Refork(); throw new Exception("Refork accepted unregistered directory"); }
            catch (InvalidOperationException) { }
            exact.Destroy();
        }
        using var original = store.Fork("main", path);
        File.WriteAllText(file, "local");
        try { using var bad = original.Refork(new CancellationToken(true)); throw new Exception("Refork ignored cancellation"); }
        catch (OperationCanceledException) { }
        Check(File.ReadAllText(file) == "local" && original.InspectChanges().Changes.Count == 1, "cancel before refork does not consume the old lease");
        using var next = original.Refork();
        try { original.Destroy(); throw new Exception("Old handle could destroy new workspace"); }
        catch (ObjectDisposedException) { }
        Check(File.ReadAllText(file) == "base-0" && next.Root == path && pool.ReadyCount == 0, "fixed path refork discards private edits and invalidates old handle");
        File.WriteAllText(file, "published");
        next.Checkpoint();
        if (!store.Publish(next, "main", next.Base).Published) throw new Exception("Fixed publish failed");
        using (var published = next.Refork())
        {
            Check(File.ReadAllText(file) == "published" && published.Base == store.Head("main") &&
                (!native || pool.Snapshot() is { ColdRents: 1, Reforked: 2 }), "fixed path follows published branch without parking");
        }
        using (var resumed = SnapshotStore.Open(store.Root).OpenWorkspace(path))
        {
            File.WriteAllText(Path.Combine(path, "sub", "f2"), "again");
            var c = resumed.Checkpoint();
            Check(c.ChangedPaths == 1 && (!native || c is { Incremental: true, HashedFiles: 1 }), "fixed path resumes from persisted parent IDs");
            resumed.Destroy();
        }
        using var tainted = store.Fork("main", path);
        File.WriteAllText(Path.Combine(path, "private"), "leak");
        long cold = pool.Snapshot().ColdRents;
        using var fresh = tainted.Refork();
        Check(pool.Snapshot().ColdRents == cold + 1 && !File.Exists(Path.Combine(path, "private")), "fixed path falls back to a clean fork on unsupported data");
        if (!native) { fresh.Destroy(); return; }
        File.WriteAllText(file, "local");
        stop = true;
        try { using var bad = fresh.Refork(cancel.Token); throw new Exception("Expected cancellation in fixed repair"); }
        catch (OperationCanceledException) { }
        stop = false;
        Check(!Directory.Exists(path) && !Directory.EnumerateFiles(Path.Combine(store.Root, "workspaces"), "*.json").Any(),
            "fixed cancellation after destructive boundary clears incomplete state");
        using var again = store.Fork("main", path);
        again.Destroy();
    }

    private static void Primed(string root)
    {
        var store = Setup(root, new() { CollectTimings = true });
        using var pool = store.EnableWorkspaceReuse("main");
        var ready = pool.WarmAsync(1).AsTask().GetAwaiter().GetResult();
        Check(ready.Ready == 1 && store.TakeTimings().Any(t => t.Phase == StorePhase.BindFork && t.JournalRecords > 0),
            "warmup verifies all newly created identities");
        string dest = Path.Combine(root, "rent");
        using (var ws = store.Fork("main", dest))
        {
            var phases = store.TakeTimings();
            Check(pool.Snapshot().Adopted == 1 && phases.Any(t => t.Phase == StorePhase.BindRecycled) &&
                !phases.Any(t => t.Phase == StorePhase.BindFork), "first warm rent bridges the idle journal window");
            File.WriteAllText(Path.Combine(dest, "sub", "f0"), "edit-0");
        }
        using (var resumed = store.OpenWorkspace(dest))
        {
            Check(resumed.Checkpoint() is { Incremental: true, HashedFiles: 1, ChangedPaths: 1 },
                "a primed rent persists a valid recovery seed");
            resumed.Destroy();
        }
        Check(pool.WarmAsync(1).AsTask().GetAwaiter().GetResult().Ready == 1, "second prime succeeded");
        var idle = Directory.EnumerateFiles(store.Root + ".warm", "f0", SearchOption.AllDirectories).Single();
        var stamp = File.GetLastWriteTimeUtc(idle);
        File.WriteAllText(idle, "fake-0");
        File.SetLastWriteTimeUtc(idle, stamp);
        using var next = store.Fork("main", Path.Combine(root, "rent2"));
        Check(File.ReadAllText(Path.Combine(next.Root, "sub", "f0")) == "base-0" && pool.Snapshot().ColdRents == 1,
            "an idle edit with restored metadata forces clean materialization");
        next.Destroy();
    }

    private static void Frontier(string root)
    {
        var store = Setup(root, new() { CollectTimings = true }, 256);
        using var pool = store.EnableWorkspaceReuse("main");
        string first = Path.Combine(root, "a"), second = Path.Combine(root, "b");
        using (var ws = store.Fork("main", first))
        {
            for (int i = 0; i < 10; i++)
            {
                string file = Path.Combine(first, "sub", $"f{i}");
                var stamp = File.GetLastWriteTimeUtc(file);
                File.WriteAllText(file, $"edit-{i}");
                File.SetLastWriteTimeUtc(file, stamp);
            }
            Check(ws.Checkpoint() is { Incremental: true, HashedFiles: 10 }, "checkpoint ten same-stamp edits");
            File.WriteAllText(Path.Combine(first, "sub", "f0"), "again");
            ws.Checkpoint();
            store.TakeTimings();
            ws.Destroy();
        }
        var snapshot = pool.Snapshot();
        Check(snapshot is { Recycled: 1, RepairedFiles: 10, RemovedFiles: 10, RetainedFiles: 246, RescannedDirectories: 0 },
            "only ten dirty files repaired after two unpublished checkpoints");
        using (var ws = store.Fork("main", second))
        {
            var phases = store.TakeTimings();
            Check(pool.Snapshot() is { ColdRents: 1, Built: 0, Adopted: 1 } &&
                !phases.Any(t => t.Phase == StorePhase.LoadIndex) && phases.Single(t => t.Phase == StorePhase.Apply).Calls == 1,
                "another destination needs no fresh generation replay or whole-tree apply");
            Check(Enumerable.Range(0, 256).All(i => File.ReadAllText(Path.Combine(second, "sub", $"f{i}")) == $"base-{i}"),
                "every file matches the original head");
            File.WriteAllText(Path.Combine(second, "sub", "f1"), "published");
            var saved = ws.Checkpoint();
            Check(saved is { Incremental: true, HashedFiles: 1 } && store.Publish(ws, "main", ws.Base).Published,
                "incremental checkpoint after reuse publishes normally");
            store.TakeTimings();
            ws.Destroy();
        }
        Check(!store.TakeTimings().Any(t => t.Phase == StorePhase.Apply || t.Phase == StorePhase.Scan && t.HashedBytes != 0) &&
            pool.Snapshot() is { Recycled: 2, Advanced: 1, RepairedFiles: 10 }, "published bytes are not written again");
        using var next = store.Fork("main", first);
        Check(File.ReadAllText(Path.Combine(first, "sub", "f1")) == "published" && next.InspectChanges().Changes.Count == 0,
            "published head and rebound file identities agree");
        string savedFile = Path.Combine(first, "sub", "f1");
        File.WriteAllText(savedFile, "saved");
        next.Checkpoint();
        Check(store.Publish(next, "main", next.Base).Published, "publish before an uncheckpointed edit");
        var time = File.GetLastWriteTimeUtc(savedFile);
        File.WriteAllText(savedFile, "leak!");
        File.SetLastWriteTimeUtc(savedFile, time);
        store.TakeTimings();
        next.Destroy();
        var scan = store.TakeTimings().Single(t => t.Phase == StorePhase.Scan);
        using var recovered = store.Fork("main", first);
        Check(scan.HashedBytes == 5 && File.ReadAllText(savedFile) == "saved" && pool.Snapshot().RepairedFiles == 11,
            "post-checkpoint edit invalidates the cached digest even with identical length and timestamp");
        recovered.Destroy();
    }

    private static void Windows(string root)
    {
        const int budget = 2000;
        var store = Setup(root, new() { JournalScanLimit = budget }, 64);
        using var pool = store.EnableWorkspaceReuse("main");
        string work = Path.Combine(root, "work"), sub = Path.Combine(work, "sub");
        using var active = store.Fork("main", work);
        int records = 0;
        for (int round = 0; round < 8 && records <= budget; round++)
        {
            for (int i = 0; i < 180; i++) File.WriteAllText(Path.Combine(root, $"noise-{round}-{i}"), "noise");
            File.WriteAllText(Path.Combine(sub, $"f{round}"), "edit");
            var saved = active.Checkpoint();
            if (!saved.Incremental || saved.HashedFiles != 1) throw new Exception("Unexpected single window fallback");
            records += saved.JournalRecords;
        }
        using var next = active.Refork();
        Check(records > budget && pool.Snapshot().Reforked == 1 &&
            ReFS.CaptureManifest(work, true).RootHash == store.Manifest(next.Base).RootHash,
            "verified windows bridge a lease longer than its per-read budget");
        for (int i = 0; i < 40; i++) File.WriteAllText(Path.Combine(sub, $"f{i}"), $"dense-{i}");
        Check(next.Checkpoint() is { Incremental: true, ScannedDirectories: 1, HashedFiles: 40, ChangedPaths: 40 },
            "dense checkpoint enumerates one stable parent, hashes every changed file");
        File.WriteAllText(Path.Combine(sub, "f0") + ":hidden", "unsupported");
        next.Checkpoint();
        File.WriteAllText(Path.Combine(sub, "f1"), "ordinary");
        next.Checkpoint();
        next.Destroy();
        Check(pool.ReadyCount == 0, "a later simple window cannot conceal an earlier unsupported stream");
    }

    private static void Namespace(string root)
    {
        var store = Setup(root);
        using var pool = store.EnableWorkspaceReuse("main");
        string path = Path.Combine(root, "work"), sub = Path.Combine(path, "sub"), moved = Path.Combine(path, "moved");
        var seed = store.Head("main");
        using (var ws = store.Fork("main", path))
        {
            Directory.Move(sub, moved);
            File.Delete(Path.Combine(moved, "f0"));
            File.WriteAllText(Path.Combine(moved, "f1"), "private");
            Directory.CreateDirectory(Path.Combine(moved, "f0", "nested"));
            var f2 = Path.Combine(moved, "f2");
            var stamp = File.GetLastWriteTimeUtc(f2);
            File.Move(f2, Path.Combine(root, "outside"));
            File.WriteAllText(f2, "leak-2");
            File.SetLastWriteTimeUtc(f2, stamp);
            var scratch = Directory.CreateDirectory(Path.Combine(path, "tmp", "more")).FullName;
            File.WriteAllText(Path.Combine(scratch, "private"), "private");
            ws.Checkpoint();
            ws.Destroy();
        }
        Check(pool.Snapshot() is { Recycled: 1, RepairedFiles: 3, RetainedFiles: 29 }, "renamed subtree repaired without replacing clean descendants");
        using (var ws = store.Fork("main", path))
        {
            Check(ReFS.CaptureManifest(path, true).RootHash == store.Manifest(seed).RootHash &&
                File.ReadAllText(Path.Combine(root, "outside")) == "base-2", "unpublished namespace edits gone; displaced file untouched");
            File.Delete(Path.Combine(sub, "f0"));
            File.Move(Path.Combine(sub, "f1"), Path.Combine(sub, "renamed"));
            Directory.CreateDirectory(Path.Combine(path, "new", "empty"));
            File.WriteAllText(Path.Combine(path, "new", "f"), "published");
            ws.Checkpoint();
            Check(store.Publish(ws, "main", seed).Published, "publish a namespace edit");
            ws.Destroy();
        }
        using (var ws = store.Fork("main", path))
        {
            Check(pool.Snapshot() is { Recycled: 2, Adopted: 2, ColdRents: 1 } &&
                ReFS.CaptureManifest(path, true).RootHash == store.Manifest(ws.Current).RootHash,
                "returned namespace follows published head, not original lease");
            Directory.Delete(sub, true);
            File.WriteAllText(sub, "file not directory");
            ws.Destroy();
        }
        using var last = store.Fork("main", path);
        Check(pool.Snapshot().Adopted == 3 && ReFS.CaptureManifest(path, true).RootHash == store.Manifest(last.Current).RootHash,
            "directory replaced by file is restored including descendants");
        last.Destroy();
    }

    private static void Advance(string root)
    {
        var store = Setup(root, new() { CompactEvery = 3 });
        using var pool = store.EnableWorkspaceReuse("main");
        string path = Path.Combine(root, "work");
        using var ws = store.Fork("main", path);
        using var writer = store.Fork(ws.Base, Path.Combine(root, "writer"));
        string file = Path.Combine(writer.Root, "sub", "f1");
        void Publish()
        {
            writer.Checkpoint();
            if (!store.Publish(writer, "main", writer.Base).Published) throw new Exception("Unexpected writer conflict");
        }
        File.WriteAllText(Path.Combine(path, "sub", "f1"), "private");
        File.WriteAllText(file, "one");
        Publish();
        ws.Destroy();
        Check(pool.Snapshot() is { Advanced: 1, RepairedFiles: 1 }, "advance during use patches a conflicting path only once");
        File.Delete(file);
        Publish();
        File.WriteAllText(file, "three");
        Publish();
        using var active = store.Fork("main", path);
        Check(pool.Snapshot() is { Advanced: 2, ColdRents: 1, Adopted: 1 } &&
            File.ReadAllText(Path.Combine(path, "sub", "f1")) == "three", "idle advance crosses compaction and delete/recreate");
        File.WriteAllText(Path.Combine(path, "sub", "f2"), "final");
        Check(active.Checkpoint() is { Incremental: true, HashedFiles: 1 }, "idle advance preserves incremental journal proof");
        active.Destroy();
        writer.Destroy();
    }

    private static void Inherit(string root)
    {
        var store = Setup(root, count: 96);
        using var pool = store.EnableWorkspaceReuse("main");
        string path = Path.Combine(root, "work");
        for (int i = 0; i < 3; i++)
        {
            using var ws = store.Fork("main", path);
            for (int j = 0; j < 64; j++) File.WriteAllText(Path.Combine(path, "sub", $"f{j}"), $"published-{i}-{j}");
            var saved = ws.Checkpoint();
            Check(saved is { Incremental: true, HashedFiles: 64 } && store.Publish(ws, "main", ws.Base).Published,
                "dense published checkpoint retains original file identities");
            ws.Destroy();
            if (i == 1) store.CollectGarbage(new() { CurrentOnly = true });
        }
        Check(pool.Snapshot() is { Adopted: 2, RepairedFiles: 0, RescannedDirectories: 3 },
            "one identity directory walk per dense return, no file replacement");
        using (var ws = store.Fork("main", path))
        {
            var live = ReFS.CaptureManifest(path, true);
            var stored = SnapshotStore.Open(store.Root).Manifest(ws.Base);
            Check(stored.Entries.SequenceEqual(live.Entries), "v2 replay after GC preserves every inherited ID, not only the root hash");
            File.WriteAllText(Path.Combine(path, "sub", "f95"), "after gc");
            ws.Checkpoint();
        }
        using var reopened = SnapshotStore.Open(store.Root).OpenWorkspace(path);
        File.WriteAllText(Path.Combine(path, "sub", "f90"), "reopened");
        Check(reopened.Checkpoint() is { Incremental: true, HashedFiles: 1, ChangedPaths: 1 }, "reopen of inherited delta tracks untouched siblings");
        reopened.Destroy();
    }

    private static void Reject(string root)
    {
        var store = Setup(root, new() { Policy = p => p == "private" ? EntryPolicy.Exclude : EntryPolicy.Track });
        using var pool = store.EnableWorkspaceReuse("main");
        string path = Path.Combine(root, "work");
        string Idle() => Directory.EnumerateDirectories(store.Root + ".warm", "entry-*", SearchOption.AllDirectories).Single();
        using (var ws = store.Fork("main", path)) ws.Destroy();
        string idle = Path.Combine(Idle(), "sub", "f0");
        var stamp = File.GetLastWriteTimeUtc(idle);
        File.WriteAllText(idle, "leak-0");
        File.SetLastWriteTimeUtc(idle, stamp);
        using (var ws = store.Fork("main", path))
        {
            Check(pool.Snapshot().ColdRents == 2 && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "base-0",
                "idle same-stamp tampering causes a cold fork");
            ws.Destroy();
        }
        File.WriteAllText(Path.Combine(Idle(), "sub", "unknown"), "leak");
        using (var ws = store.Fork("main", path))
        {
            Check(pool.Snapshot().ColdRents == 3 && !File.Exists(Path.Combine(path, "sub", "unknown")), "unknown idle entry prevents adoption");
            File.WriteAllText(Path.Combine(path, "private"), "excluded");
            ws.Destroy();
        }
        Check(pool.ReadyCount == 0, "excluded path prevents recycling");
        using (var ws = store.Fork("main", path))
        {
            File.WriteAllText(Path.Combine(path, "sub", "f0") + ":hidden", "leak");
            ws.Destroy();
        }
        Check(pool.ReadyCount == 0, "alternate streams prevent recycling");
        using var replaced = store.Fork("main", path);
        string away = Path.Combine(root, "moved");
        Directory.Move(path, away);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "unrelated"), "keep");
        try { replaced.Destroy(); throw new Exception("Accepted replacement root"); }
        catch (IOException) { }
        Check(File.ReadAllText(Path.Combine(path, "unrelated")) == "keep", "root substitution cannot authorize deletion");
        Directory.Delete(path, true);
        Directory.Move(away, path);
        replaced.Destroy();
        string entry = Idle();
        Directory.Move(entry, Path.Combine(root, "unparked"));
        Directory.CreateDirectory(entry);
        string foreign = Path.Combine(entry, "foreign");
        File.WriteAllText(foreign, "keep");
        using var clean = store.Fork("main", path);
        Check(File.Exists(foreign) && !File.Exists(Path.Combine(path, "foreign")), "replaced idle root is neither moved nor adopted");
        clean.Destroy();
        pool.Dispose();
        Check(File.ReadAllText(foreign) == "keep", "pool disposal never sweeps a substituted root");
    }

    private static void Interrupted(string root)
    {
        using var cancel = new CancellationTokenSource();
        bool interrupt = false;
        var store = Setup(root, new() { Policy = _ =>
        {
            if (interrupt) cancel.Cancel();
            return EntryPolicy.Track;
        }});
        using var pool = store.EnableWorkspaceReuse("main", new() { Capacity = 1, MaxConcurrency = 1 });
        string path = Path.Combine(root, "work");
        using var ws = store.Fork("main", path);
        File.WriteAllText(Path.Combine(path, "sub", "f0"), "private");
        interrupt = true;
        try { ws.Destroy(cancel.Token); throw new Exception("Expected interrupted repair"); }
        catch (OperationCanceledException) { }
        interrupt = false;
        Check(pool.ReadyCount == 0 && !Directory.Exists(path) &&
            !Directory.EnumerateDirectories(store.Root + ".warm", "entry-*", SearchOption.AllDirectories).Any(),
            "cancellation after move drops the partial private tree");
        using var next = store.Fork("main", path);
        next.Destroy();
        Check(pool.ReadyCount == 1, "cancelled return releases both slot and capacity");

        // Wait until a return owns the repair slot. Closing the pool must cancel that private
        // operation, not the caller's Destroy, and drain it before disposing any shared handles.
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        bool pause = false;
        var other = Setup(Path.Combine(root, "closing"), new() { Policy = _ =>
        {
            if (pause)
            {
                entered.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Return barrier");
            }
            return EntryPolicy.Track;
        }});
        using var closing = other.EnableWorkspaceReuse("main");
        using var outstanding = other.Fork("main", path);
        File.WriteAllText(Path.Combine(path, "sub", "f1"), "changed");
        pause = true;
        var returning = Task.Run(() => outstanding.Destroy());
        if (!entered.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Return did not start");
        var close = Task.Run(closing.Dispose);
        try
        {
            if (!SpinWait.SpinUntil(() =>
            {
                try { closing.WarmAsync(0).AsTask().GetAwaiter().GetResult(); return false; }
                catch (ObjectDisposedException) { return true; }
            }, TimeSpan.FromSeconds(5))) throw new TimeoutException("Pool did not close");
        }
        finally { resume.Set(); }
        Task.WhenAll(returning, close).GetAwaiter().GetResult();
        Check(!Directory.Exists(path) && !Directory.EnumerateDirectories(other.Root + ".warm").Any(),
            "disposal waits for racing return without leaking a tree or cancelling Destroy");
    }
}
