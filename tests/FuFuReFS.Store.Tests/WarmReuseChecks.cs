using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Targeted checks for two pool optimizations: choosing the stale idle entry closest to the branch head, and
/// repairing an entry in place when the change is cheap in bytes even though it exceeds the entry ratio.
/// The caller supplies a temporary directory; every case creates, uses and removes its own store below it.
/// </summary>
internal static class WarmReuseChecks
{
    private const int BigBytes = 256 * 1024;

    internal static async Task Run(string root, bool native)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A temporary root is required.", nameof(root));
        string run = Path.Combine(Path.GetFullPath(root), "warm-reuse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            await NearestAsync(Case(run, "nearest"));
            await FallbackAsync(Case(run, "fallback"));
            await ByteBudgetAsync(Case(run, "byte-budget"));
            await ByteBudgetAsync(Case(run, "byte-budget-off"), enabled: false);
            await EntryCapAsync(Case(run, "entry-cap"));
            if (native)
            {
                await ReturnBudgetAsync(Case(run, "return-budget"));
                await ReturnBudgetAsync(Case(run, "return-budget-off"), enabled: false);
            }
            Check(true, "all warm reuse checks");
        }
        finally
        {
            try { ReFS.DeleteDirectory(run); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Two idle entries at two baselines. The older one needs three changed files, the newer one only two:
    // the rent must repair the nearer entry instead of spending its single attempt on the far one.
    private static async Task NearestAsync(string caseDir)
    {
        Action<string>? duringCopy = null;
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"), new()
        {
            Policy = name => { duringCopy?.Invoke(name); return EntryPolicy.Track; }
        });
        store.Initialize("main", NewFiles(caseDir, "source", 10));
        using var pool = new WarmPool(store, "main", new() { Capacity = 2, MaxConcurrency = 1, AutoRefill = false });
        var seed = store.Head("main");
        using var writer = store.Fork(seed, Path.Combine(caseDir, "writer"));
        Check((await pool.WarmAsync(1)) is { Built: 1, Ready: 1 }, "one idle entry is built at the seed head");

        // Publish from inside the copy of the next entry, so the two idle entries end up on different baselines.
        File.WriteAllText(Path.Combine(writer.Root, "f0.txt"), "late-0");
        duringCopy = _ =>
        {
            duringCopy = null;
            writer.Checkpoint();
            Check(store.Publish(writer, "main", seed).Published, "publish while the next entry is copied");
        };
        var shifted = await pool.WarmAsync(1);
        duringCopy = null;
        var head2 = store.Head("main");
        Check(shifted is { Built: 1, Advanced: 1 } && pool.ReadyCount == 2 && head2 != seed,
            "the second entry rolled to the head that moved during its copy");

        using (var later = store.Fork(head2, Path.Combine(caseDir, "later")))
        {
            File.WriteAllText(Path.Combine(later.Root, "f1.txt"), "late-1");
            File.WriteAllText(Path.Combine(later.Root, "f2.txt"), "late-2");
            later.Checkpoint();
            Check(store.Publish(later, "main", head2).Published, "publish a two file change");
        }
        var head = store.Head("main");

        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rent"));
        var snapshot = pool.Snapshot();
        Check(lease.FromWarmPool && lease.Base == head && snapshot is { Adopted: 1, ColdRents: 0, AdvanceFailed: 0 },
            "a rent repairs the closest idle entry instead of forking cold");
        Check(snapshot is { Advanced: 2, Evicted: 0, Built: 2 } && pool.ReadyCount == 1,
            "only the nearer entry was touched; the far one stays idle");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f0.txt")) == "late-0" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f1.txt")) == "late-1" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f2.txt")) == "late-2" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f3.txt")) == "seed-3",
            "the repaired entry matches the new head and keeps untouched files");
    }

    // The nearest entry can no longer be trusted. The rent must drop exactly that entry and repair the next
    // closest one instead of forking cold, and the rejected tree must not be delivered.
    private static async Task FallbackAsync(string caseDir)
    {
        Action<string>? duringCopy = null;
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"), new()
        {
            Policy = name => { duringCopy?.Invoke(name); return EntryPolicy.Track; }
        });
        store.Initialize("main", NewFiles(caseDir, "source", 10));
        using var pool = new WarmPool(store, "main", new() { Capacity = 2, MaxConcurrency = 1, AutoRefill = false });
        var seed = store.Head("main");
        using var writer = store.Fork(seed, Path.Combine(caseDir, "writer"));
        Check((await pool.WarmAsync(1)) is { Built: 1, Ready: 1 }, "one idle entry is built at the seed head");
        File.WriteAllText(Path.Combine(writer.Root, "f0.txt"), "late-0");
        duringCopy = _ =>
        {
            duringCopy = null;
            writer.Checkpoint();
            Check(store.Publish(writer, "main", seed).Published, "publish while the next entry is copied");
        };
        Check((await pool.WarmAsync(1)) is { Built: 1, Advanced: 1 } && pool.ReadyCount == 2,
            "two idle entries sit on two baselines");
        duringCopy = null;

        // The newer entry is the one carrying the published edit. Make one of its files disagree with its proof.
        string newest = Entries(store).Single(e => File.ReadAllText(Path.Combine(e, "f0.txt")) == "late-0");
        File.WriteAllText(Path.Combine(newest, "f1.txt"), "evil");
        var head2 = store.Head("main");
        using (var later = store.Fork(head2, Path.Combine(caseDir, "later")))
        {
            File.WriteAllText(Path.Combine(later.Root, "f1.txt"), "late-1");
            later.Checkpoint();
            Check(store.Publish(later, "main", head2).Published, "publish a single file change");
        }
        var head = store.Head("main");

        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rent"));
        Check(lease.FromWarmPool && lease.Base == head &&
              pool.Snapshot() is { Adopted: 1, ColdRents: 0, AdvanceFailed: 1, Evicted: 1 },
            "a rent drops the rejected nearest entry and repairs the next closest one");
        Check(File.ReadAllText(Path.Combine(lease.Destination, "f0.txt")) == "late-0" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f1.txt")) == "late-1" &&
              File.ReadAllText(Path.Combine(lease.Destination, "f2.txt")) == "seed-2",
            "the fallback entry matches the head and never carries the rejected bytes");
    }

    // One large file plus tiny ones: replacing two tiny files is far more than the entry ratio allows and far
    // less than cloning the tree again, so the byte budget decides. Zero turns that budget off.
    private static async Task ByteBudgetAsync(string caseDir, bool enabled = true)
    {
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"));
        store.Initialize("main", Mixed(caseDir, 6));
        var options = new WarmPoolOptions { Capacity = 1, MaxConcurrency = 1 };
        if (!enabled) options = options with { RepairByteRatio = 0 };
        using var pool = new WarmPool(store, "main", options);
        Check((await pool.WarmAsync(1)) is { Built: 1, Ready: 1 }, "one mixed tree entry is warmed");

        var head = Publish(store, caseDir, "main", "tiny", work =>
        {
            File.WriteAllText(Path.Combine(work, "s0.txt"), "edited-0");
            File.WriteAllText(Path.Combine(work, "s1.txt"), "edited-1");
        });
        var report = await pool.WarmAsync(1);
        if (!enabled)
        {
            Check(report is { Built: 1, Advanced: 0, Evicted: 1 } &&
                  pool.Snapshot() is { Advanced: 0, IncrementalRepairs: 0, AdvanceFailed: 0 },
                "a zero byte budget keeps the entry ratio as the only rule");
            return;
        }
        Check(report is { Built: 0, Advanced: 1, Evicted: 0 } &&
              pool.Snapshot() is { Advanced: 1, IncrementalRepairs: 1, AdvanceFailed: 0, Built: 1 },
            "two tiny edits in a seven entry tree are repaired in place instead of rebuilt");
        Check(Throws<ArgumentOutOfRangeException>(() => new WarmPool(store, "main", new() { RepairByteRatio = 1.5 })),
            "a byte budget outside zero and one is rejected");
        using var lease = await pool.RentAsync(Path.Combine(caseDir, "rent"));
        Check(lease.FromWarmPool && lease.Base == head && new FileInfo(Path.Combine(lease.Destination, "big.bin")).Length == BigBytes &&
              File.ReadAllText(Path.Combine(lease.Destination, "s0.txt")) == "edited-0" &&
              File.ReadAllText(Path.Combine(lease.Destination, "s1.txt")) == "edited-1" &&
              File.ReadAllText(Path.Combine(lease.Destination, "s2.txt")) == "seed-2",
            "the repaired entry carries the head content and the untouched large file");
    }

    // The byte budget never chases the head entry by entry: replacing more than half of the entries rebuilds.
    private static async Task EntryCapAsync(string caseDir)
    {
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"));
        store.Initialize("main", Mixed(caseDir, 5));
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, MaxConcurrency = 1 });
        Check((await pool.WarmAsync(1)) is { Built: 1, Ready: 1 }, "one mixed tree entry is warmed");

        Publish(store, caseDir, "main", "four", work =>
        {
            for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(work, "s" + i + ".txt"), "mass-" + i);
        });
        var report = await pool.WarmAsync(1);
        Check(report is { Built: 1, Advanced: 0, Evicted: 1 } &&
              pool.Snapshot() is { Advanced: 0, IncrementalRepairs: 0, AdvanceFailed: 0 },
            "a byte cheap change of more than half the entries is rebuilt, not repaired");
    }

    // A returned tree follows a head that moved while it was checked out. The same byte budget decides whether
    // the private repair keeps the tree or the whole lease is discarded.
    private static async Task ReturnBudgetAsync(string caseDir, bool enabled = true)
    {
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"));
        store.Initialize("main", Mixed(caseDir, 6));
        var seed = store.Head("main");
        var options = new WarmPoolOptions { Capacity = 1 };
        if (!enabled) options = options with { RepairByteRatio = 0 };
        using var pool = store.EnableWorkspaceReuse("main", options);
        using var active = store.Fork("main", Path.Combine(caseDir, "work"));
        using (var writer = store.Fork(seed, Path.Combine(caseDir, "writer")))
        {
            File.WriteAllText(Path.Combine(writer.Root, "s0.txt"), "head-0");
            File.WriteAllText(Path.Combine(writer.Root, "s1.txt"), "head-1");
            writer.Checkpoint();
            Check(store.Publish(writer, "main", seed).Published, "advance the head while a lease is active");
        }
        active.Destroy();
        if (!enabled)
        {
            Check(pool.Snapshot() is { Recycled: 0, IncrementalRepairs: 0, RecycleMisses: 1 } && pool.ReadyCount == 0,
                "a zero byte budget discards a return whose head change exceeds the entry ratio");
            return;
        }
        Check(pool.Snapshot() is { Recycled: 1, IncrementalRepairs: 1, RecycleMisses: 0 } && pool.ReadyCount == 1,
            "a returned tree with two tiny head edits is repaired instead of destroyed");
        using var next = store.Fork("main", Path.Combine(caseDir, "next"));
        Check(pool.Snapshot() is { Adopted: 1, ColdRents: 1 } && next.Base == store.Head("main") &&
              File.ReadAllText(Path.Combine(next.Root, "s0.txt")) == "head-0" &&
              File.ReadAllText(Path.Combine(next.Root, "s1.txt")) == "head-1" &&
              new FileInfo(Path.Combine(next.Root, "big.bin")).Length == BigBytes,
            "the next tenant receives the repaired tree at the new head");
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

    private static string NewFiles(string caseDir, string name, int files, string prefix = "f")
    {
        string source = Directory.CreateDirectory(Path.Combine(caseDir, name)).FullName;
        for (int i = 0; i < files; i++) File.WriteAllText(Path.Combine(source, prefix + i + ".txt"), "seed-" + i);
        return source;
    }

    /// <summary>One dominant file next to <paramref name="small"/> tiny ones, so entry count and byte count disagree.</summary>
    private static string Mixed(string caseDir, int small)
    {
        string source = NewFiles(caseDir, "source", small, "s");
        var big = new byte[BigBytes];
        for (int i = 0; i < big.Length; i++) big[i] = (byte)(i * 31 + 7);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), big);
        return source;
    }

    private static string Case(string parent, string name) =>
        Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    /// <summary>Entry directories of every pool that used the default pool directory of <paramref name="store"/>.</summary>
    private static string[] Entries(SnapshotStore store)
    {
        string baseDirectory = store.Root + ".warm";
        return Directory.Exists(baseDirectory)
            ? Directory.GetDirectories(baseDirectory, "entry-*", SearchOption.AllDirectories)
            : [];
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("WarmReuseChecks: " + label);
        Console.WriteLine("PASS warm reuse: " + label);
    }
}
