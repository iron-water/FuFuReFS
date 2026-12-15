using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Targeted checks for rolling idle warm entries forward when the branch head advances. The caller supplies the temporary
/// directory; each case creates, uses and removes its own store below it.
/// </summary>
internal static class WarmAdvanceChecks
{
    public static async Task Run(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A temporary root is required.", nameof(root));
        string run = Path.Combine(Path.GetFullPath(root), "warm-advance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            await RollsForwardAsync(Case(run, "roll-forward"));
            await RentAfterPublishAsync(Case(run, "rent-after-publish"));
            await MultiplePublishes(Case(run, "multi-head"));
            await RatioAsync(Case(run, "ratio"));
            await TamperedAsync(Case(run, "tampered"));
            await CancelledAsync(Case(run, "cancelled"));
            await ConcurrentAsync(Case(run, "concurrent"));
            await RefillAsync(Case(run, "refill"), competingBuild: true);
            await RefillAsync(Case(run, "refill-advance"), competingBuild: false);
            await InterruptedBuildAsync(Case(run, "interrupted-build"));
            await ReclaimAsync(Case(run, "reclaim"));
            Check(true, "all warm advance checks");
        }
        finally
        {
            try { ReFS.DeleteDirectory(run); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RollsForwardAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 4));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1, AdvanceRatio = 1.0 });

        var cold = await pool.WarmAsync(1);
        Check(cold is { Built: 1, Ready: 1 } && pool.ReadyCount == 1, "warm one idle entry");
        Check(WarmEntries(store).Length == 1, "the idle entry is a materialized tree");
        var idle = await pool.WarmAsync(1);
        Check(idle is { Built: 0, Advanced: 0 } && pool.ReadyCount == 1, "an entry that already matches the head is kept as is");

        var head = Publish(store, caseDir, "main", "small", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "rolled"));

        var warm = await pool.WarmAsync(1);
        Check(warm is { Built: 0, Advanced: 1 }, "a small delta rolls the idle entry forward instead of rebuilding it");
        Check(pool.Snapshot() is { Advanced: 1, AdvanceFailed: 0, Built: 1, Evicted: 0, Adopted: 0 },
            "counters report one roll forward and no rebuild");

        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rented"));
        Check(lease.FromWarmPool, "a rolled-forward entry is still rented from the pool");
        Check(lease.Base == head && store.Head("main") == head, "the rolled-forward entry is based on the new head");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f0.txt")) == "rolled", "the roll forward applied the new content");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f3.txt")) == "seed-3", "the roll forward kept untouched files");
        Check(pool.Snapshot() is { Adopted: 1, Advanced: 1 }, "adoption keeps the roll forward counters");
        var file = Path.Combine(lease.Destination, "f3.txt");
        var stamp = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "EDIT-3");
        File.SetLastWriteTimeUtc(file, stamp);
        var saved = lease.Workspace.Checkpoint();
        using var reader = new StreamReader(store.OpenRead(saved.Id, "f3.txt"));
        Check(saved.ChangedPaths == 1 && reader.ReadToEnd() == "EDIT-3", "rolled entry discards stale creation identities");
    }

    private static async Task RentAfterPublishAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 4));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1, AdvanceRatio = 1.0 });
        Check((await pool.WarmAsync(1)) is { Built: 1, Ready: 1 }, "warm one idle entry");

        var head = Publish(store, caseDir, "main", "rent", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "rented"));

        // No warm request in between: the rent itself rolls the only idle entry forward in its build slot.
        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rented"));
        Check(lease.FromWarmPool, "a rent right after a publish rolls the idle entry forward instead of forking");
        Check(lease.Base == head, "the rented entry is based on the published head");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f0.txt")) == "rented", "the rent sees the published content");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f3.txt")) == "seed-3", "the rent keeps untouched files");
        var snapshot = pool.Snapshot();
        Check(snapshot is { Adopted: 1, Advanced: 1, AdvanceFailed: 0, ColdRents: 0 },
            "the rent advanced one entry, forked nothing and counted one adoption");
        Check(snapshot.Built >= 1, "the roll forward did not inherit the fork path");
    }

    private static async Task MultiplePublishes(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 10));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1 });
        await pool.WarmAsync();
        Publish(store, caseDir, "main", "delete", work => File.Delete(Path.Combine(work, "f1.txt")));
        Publish(store, caseDir, "main", "recreate", work => File.WriteAllText(Path.Combine(work, "f1.txt"), "new"));
        var head = Publish(store, caseDir, "main", "another", work => File.WriteAllText(Path.Combine(work, "f2.txt"), "last"));
        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rented"));
        Check(lease.FromWarmPool && lease.Base == head && File.ReadAllText(Path.Combine(lease.Destination, "f1.txt")) == "new" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f2.txt")) == "last", "roll over multiple deltas including delete and recreate");
    }

    private static async Task RatioAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 10));
        Check(Throws<ArgumentOutOfRangeException>(() => new WarmPool(store, "main", new() { AdvanceRatio = 1.5 })),
            "an out of range advance ratio is rejected");

        // The default threshold is 0.2 of the entries in the new head, so 1/10 rolls forward and 4/10 rebuilds.
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1 });
        await pool.WarmAsync(1);

        Publish(store, caseDir, "main", "one", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "one"));
        var small = await pool.WarmAsync(1);
        Check(small is { Built: 0, Advanced: 1 }, "one changed entry in ten rolls forward at the default ratio");

        Publish(store, caseDir, "main", "four", work =>
        {
            for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(work, "f" + i + ".txt"), "four-" + i);
        });
        var large = await pool.WarmAsync(1);
        Check(large is { Built: 1, Advanced: 0 }, "four changed entries in ten exceed the ratio and rebuild");
        Check(pool.Snapshot() is { Advanced: 1, AdvanceFailed: 0, Built: 2, Evicted: 1 },
            "a rebuild replaces the stale entry instead of patching it");

        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rented"));
        Check(lease.FromWarmPool && File.ReadAllText(Path.Combine(lease.Destination, "f0.txt")) == "four-0",
            "the rebuilt entry carries the new head");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f9.txt")) == "seed-9", "the rebuilt entry keeps untouched files");
    }

    private static async Task TamperedAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 3));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1, AdvanceRatio = 1.0 });
        await pool.WarmAsync(1);

        var entries = WarmEntries(store);
        Check(entries.Length == 1 && File.Exists(Path.Combine(entries[0], "f1.txt")), "the pool entry holds a copy of the tree");
        // Identities, timestamps and hashes guard the copy: a tree that no longer matches its manifest is never patched.
        File.WriteAllText(Path.Combine(entries[0], "f1.txt"), "tampered");
        Publish(store, caseDir, "main", "delete", work => File.Delete(Path.Combine(work, "f1.txt")));

        var warm = await pool.WarmAsync(1);
        Check(warm is { Built: 1, Advanced: 0 }, "a copy that no longer matches its manifest is rebuilt, not patched");
        Check(pool.Snapshot() is { Advanced: 0, AdvanceFailed: 1, Built: 2, Evicted: 1 },
            "the rejected roll forward counts as a failure and drops the copy");
        Check(!Directory.Exists(entries[0]) && pool.ReadyCount == 1, "a fresh entry replaces the rejected copy");

        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rented"));
        Check(lease.FromWarmPool && !File.Exists(Path.Combine(lease.Destination, "f1.txt")),
            "the replacement entry matches the new head");
    }

    private static async Task CancelledAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 3));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1, AdvanceRatio = 1.0 });
        await pool.WarmAsync(1);
        Publish(store, caseDir, "main", "cancel", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "cancelled"));

        using var cts = new CancellationTokenSource();
        Task<WarmPoolReport>? pending = null;
        Exception? cancelled = null;
        // Holding the store collection lock keeps the roll forward between its queue entry and the patch, so the
        // cancellation lands while the entry is in flight instead of before or after it.
        using (new FileStream(Path.Combine(store.Root, "locks", "gc"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // WarmAsync runs the build synchronously, so it has to start on a pool thread to stay cancellable here.
            pending = Task.Run(() => pool.WarmAsync(1, cts.Token).AsTask());
            bool inFlight = WaitUntil(() => pool.ReadyCount == 0, TimeSpan.FromSeconds(20));
            cts.Cancel();
            Check(inFlight, "the stale entry leaves the idle queue while it is rolled forward");
        }

        try { await pending!; }
        catch (OperationCanceledException e) { cancelled = e; }
        Check(cancelled is OperationCanceledException, "a cancelled roll forward rethrows");
        Check(pool.Snapshot() is { Advanced: 0, AdvanceFailed: 1 } && pool.ReadyCount == 0,
            "the cancelled entry is discarded and counted as a failure");

        var rebuilt = await pool.WarmAsync(1);
        Check(rebuilt is { Built: 1 } && pool.ReadyCount == 1, "the pool keeps warming after a cancelled roll forward");
    }

    private static async Task ConcurrentAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 4));
        using var pool = new WarmPool(store, "main", new() { Capacity = 3, MaxConcurrency = 2, AdvanceRatio = 1.0 });
        Check((await pool.WarmAsync(3)) is { Built: 3 }, "warm three idle entries");
        Publish(store, caseDir, "main", "roll-all", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "concurrent"));

        var requests = new Task<WarmPoolReport>[6];
        for (int i = 0; i < requests.Length; i++) requests[i] = Task.Run(() => pool.WarmAsync(1).AsTask());
        await Task.WhenAll(requests);

        Check(pool.Snapshot() is { Advanced: 3, AdvanceFailed: 0 },
            "concurrent requests roll every idle entry forward exactly once");
        Check(pool.Snapshot() is { Built: 3 } && pool.ReadyCount == 3,
            "rolling forward builds no replacements and loses no entry");
    }

    private static async Task RefillAsync(string caseDir, bool competingBuild)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int block = 0;
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"), new()
        {
            Policy = _ =>
            {
                if (Interlocked.Exchange(ref block, 0) == 1)
                {
                    started.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Refill was not released.");
                }
                return EntryPolicy.Track;
            }
        });
        store.Initialize("main", NewSource(caseDir, 10));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 2 });
        await pool.WarmAsync();
        Volatile.Write(ref block, 1);
        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rent"));
        try
        {
            Check(lease.FromWarmPool && started.Wait(TimeSpan.FromSeconds(3)), "a hit starts the default automatic refill");
            var concurrent = await pool.WarmAsync();
            Check(concurrent is { Built: 0, Ready: 0, Skipped: false } && WarmEntries(store).Length == 1,
                "an explicit request does not clone the last slot twice during automatic refill");
            File.WriteAllText(Path.Combine(lease.Destination, "f0.txt"), "next");
            lease.Workspace.Checkpoint();
            Check(store.Publish(lease.Workspace, "main", lease.Base).Published, "publish during an automatic refill");
            if (competingBuild)
                Check((await pool.WarmAsync()) is { Built: 1, Ready: 1 }, "an old clone does not reserve a slot for a newer head");
        }
        finally { release.Set(); }
        Check(WaitUntil(() => pool.Snapshot().PendingWarmRequests == 0, TimeSpan.FromSeconds(3)) &&
            pool.Snapshot() is { Ready: 1, Built: 2, AdvanceFailed: 0 } &&
            pool.Snapshot().Advanced == (competingBuild ? 0 : 1) &&
            File.ReadAllText(Path.Combine(WarmEntries(store).Single(), "f0.txt")) == "next",
            competingBuild ? "the competing build keeps its slot" : "the automatic clone catches up in its original slot");
        using var next = await pool.RentAsync(Path.Combine(caseDir, "next"));
        Check(next.FromWarmPool && next.Base == store.Head("main") &&
            File.ReadAllText(Path.Combine(next.Destination, "f0.txt")) == "next" &&
            File.ReadAllText(Path.Combine(next.Destination, "f9.txt")) == "seed-9", "the next tenant gets the updated tree");
    }

    // Publish from the serial policy callback after PrepareFork selected the old head. The next Apply
    // sees the materialized file, so cancellation there exercises the patch, not the initial copy.
    private static async Task InterruptedBuildAsync(string caseDir)
    {
        Action<string>? duringCopy = null;
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"), new()
        {
            Policy = name => { duringCopy?.Invoke(name); return EntryPolicy.Track; }
        });
        var seed = store.Initialize("main", NewSource(caseDir, 10));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, AutoRefill = false });
        using var writer = store.Fork(seed, Path.Combine(caseDir, "writer"));
        for (int i = 0; i < 3; i++) File.WriteAllText(Path.Combine(writer.Root, $"f{i}.txt"), "new");
        writer.Checkpoint();
        duringCopy = _ =>
        {
            duringCopy = null;
            Check(store.Publish(writer, "main", seed).Published, "publish a large change during a build");
        };
        Check((await pool.WarmAsync()) is { Built: 0, Advanced: 0, Ready: 0, Evicted: 1 } &&
            pool.Snapshot() is { Evicted: 1, AdvanceFailed: 0 }, "a build obeys the default advance ratio");

        using var cts = new CancellationTokenSource();
        File.WriteAllText(Path.Combine(writer.Root, "f0.txt"), "last");
        writer.Checkpoint();
        duringCopy = _ =>
        {
            var path = WarmEntries(store).Single();
            Check(store.Publish(writer, "main", writer.Base).Published, "publish a small change during a build");
            duringCopy = name => { if (File.Exists(Path.Combine(path, name))) cts.Cancel(); };
        };
        bool cancelled = false;
        try { await pool.WarmAsync(1, cts.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        duringCopy = null;
        Check(cancelled && pool.Snapshot() is { Ready: 0, AdvanceFailed: 1, PendingWarmRequests: 0 } &&
            WarmEntries(store).Length == 0, "cancelling the patch drops the in-flight copy");
        Check((await pool.WarmAsync()) is { Ready: 1, Built: 1 }, "the next build can claim the cancelled reservation");
    }

    private static async Task ReclaimAsync(string caseDir)
    {
        var store = NewStore(caseDir);
        store.Initialize("main", NewSource(caseDir, 3));
        using var pool = new WarmPool(store, "main", new() { Capacity = 2, MaxConcurrency = 1 });
        Check((await pool.WarmAsync(2)) is { Built: 2, Ready: 2 }, "warm two idle entries");
        Publish(store, caseDir, "main", "reclaim", work => File.WriteAllText(Path.Combine(work, "f0.txt"), "reclaimed"));

        Check(pool.EvictStale() == 2 && pool.ReadyCount == 0, "EvictStale still drops entries from older generations");
        Check(pool.Snapshot() is { Evicted: 2, Advanced: 0 }, "stale reclamation is not counted as a roll forward");
        Check(WarmEntries(store).Length == 0, "the reclaimed directories are gone");
    }

    private static SnapshotStore NewStore(string caseDir) => SnapshotStore.Open(Path.Combine(caseDir, "store"));

    private static string NewSource(string caseDir, int files)
    {
        string source = Directory.CreateDirectory(Path.Combine(caseDir, "source")).FullName;
        for (int i = 0; i < files; i++)
            File.WriteAllText(Path.Combine(source, "f" + i + ".txt"), "seed-" + i);
        return source;
    }

    /// <summary>Publishes one edit on <paramref name="branch"/> and returns the new head.</summary>
    private static GenerationId Publish(SnapshotStore store, string caseDir, string branch, string name, Action<string> edit)
    {
        string work = Path.Combine(caseDir, "work-" + name);
        var workspace = store.Fork(branch, work);
        var expected = workspace.Base;
        try
        {
            edit(work);
            workspace.Checkpoint();
            var publish = store.Publish(workspace, branch, expected);
            Check(publish.Published, "publish the " + name + " edit");
            return publish.Head;
        }
        finally
        {
            workspace.Destroy();
        }
    }

    /// <summary>Entry directories of every pool that used the default pool directory of <paramref name="store"/>.</summary>
    private static string[] WarmEntries(SnapshotStore store)
    {
        string baseDirectory = store.Root + ".warm";
        return Directory.Exists(baseDirectory)
            ? Directory.GetDirectories(baseDirectory, "entry-*", SearchOption.AllDirectories)
            : [];
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    private static string Case(string parent, string name) =>
        Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("WarmAdvanceChecks: " + label);
        Console.WriteLine("PASS " + label);
    }
}
