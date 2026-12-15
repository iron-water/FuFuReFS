using FuFuReFS;
using FuFuReFS.Store;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace WorkspaceReuse;

/// <summary>
/// Multi-tenant amortization experiment. One pool serves N sequential tenants. The branch head either stays
/// fixed or advances through one publish per tenant, and the used directory is recycled by a direct fork, by
/// the pool's own background refill, or by an explicit return. Only paths below the unique directory created
/// under the given parent are touched, and that directory is removed at the end.
/// </summary>
internal static class Repeat
{
    private const string Branch = "main";
    private const int Files = 10_000;

    private const string Header =
        "tasks,capacity,head,strategy,recycle,hits,hit_rate,final_hit,return_rejected,queued_reclaims,cold_rents," +
        "pool_built,pool_advanced,pool_evicted,prepare_ms,rent_ms,edit_ms,max_cycle_ms,release_ms,task_total_ms," +
        "refill_ms,reclaim_drain_ms,dispose_ms,wall_ms,ready_after_refill,head_bytes,free_before,free_min,free_after,peak_bytes,verified";

    internal static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string? parent = null, output = null;
        string recycle = "sync";
        var tasks = new List<int> { 1, 2, 5, 20 };
        var capacities = new List<int> { 1, 2 };
        var heads = new List<string> { "fixed", "advance" };
        var strategies = new List<string> { "explicit", "auto", "cold" };
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i];
            string Take() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing value after " + option);
            switch (option)
            {
                case "--tasks": tasks = Split(Take(), int.Parse); break;
                case "--capacity": capacities = Split(Take(), int.Parse); break;
                case "--head": heads = Split(Take(), s => s); break;
                case "--strategy": strategies = Split(Take(), s => s); break;
                case "--recycle": recycle = Take(); break;
                case "--out": output = Take(); break;
                default:
                    if (option.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Unknown option " + option);
                    if (parent is not null) throw new ArgumentException("Only one parent directory may be given.");
                    parent = option;
                    break;
            }
        }

        if (parent is null)
            throw new ArgumentException("Usage: --repeat <ReFS parent> [--tasks 1,2,5,20] [--capacity 1,2] " +
                "[--head fixed,advance] [--strategy explicit,auto,cold] [--recycle sync|deferred] [--out file.csv]");
        if (tasks.Count == 0 || tasks.Any(t => t < 1)) throw new ArgumentException("--tasks needs positive counts.");
        if (capacities.Count == 0 || capacities.Any(c => c < 1)) throw new ArgumentException("--capacity needs positive values.");
        foreach (string head in heads)
            if (head is not ("fixed" or "advance")) throw new ArgumentException("--head accepts fixed and advance.");
        foreach (string strategy in strategies)
            if (strategy is not ("explicit" or "auto" or "cold"))
                throw new ArgumentException("--strategy accepts explicit, auto and cold.");
        if (recycle is not ("sync" or "deferred")) throw new ArgumentException("--recycle accepts sync and deferred.");
        if (recycle == "deferred" && strategies.Contains("explicit"))
            throw new ArgumentException("--recycle deferred covers cold and auto; an explicit return already parks the tree.");

        if (!ReFS.Probe(parent).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
        string root = Directory.CreateDirectory(Path.Combine(parent, "reuse-" + Guid.NewGuid().ToString("N"))).FullName;
        var volume = new DriveInfo(Path.GetPathRoot(root)!);
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            string work = Path.Combine(root, "work");
            byte[] content = new byte[1024];
            for (int i = 0; i < Files; i++)
            {
                if (i % 100 == 0) Directory.CreateDirectory(Path.Combine(source, $"d{i / 100}"));
                BitConverter.TryWriteBytes(content, i);
                File.WriteAllBytes(Path.Combine(source, $"d{i / 100}", $"f{i}"), content);
            }

            var store = SnapshotStore.Open(Path.Combine(root, "store"));
            store.Initialize(Branch, source);

            var lines = new List<string> { Header };
            Console.WriteLine(Header);
            foreach (string strategy in strategies)
                foreach (string head in heads)
                    foreach (int capacity in capacities)
                        foreach (int count in tasks)
                        {
                            string row = await OneAsync(store, work, volume, new Case(count, capacity, head == "advance", strategy, recycle == "deferred"));
                            lines.Add(row);
                            Console.WriteLine(row);
                        }

            if (output is not null)
            {
                string full = Path.GetFullPath(output);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllLines(full, lines, new UTF8Encoding(false));
                Console.WriteLine("wrote " + full);
            }
            return 0;
        }
        finally
        {
            ReFS.DeleteDirectory(root);
        }
    }

    private static List<T> Split<T>(string value, Func<string, T> parse) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(parse).ToList();

    private sealed record Case(int Tasks, int Capacity, bool AdvanceHead, string Strategy, bool DeferredRecycle)
    {
        public string Head => AdvanceHead ? "advance" : "fixed";
    }

    private static async Task<string> OneAsync(SnapshotStore store, string work, DriveInfo volume, Case c)
    {
        var options = new WarmPoolOptions
        {
            Enabled = c.Strategy != "cold",
            Capacity = c.Capacity,
            AutoRefill = c.Strategy == "auto",
            MaxConcurrency = 2,
            QueueLimit = 16,
        };

        // Charged segments only. Verification scans and manifest reads run outside every segment.
        double prepare = 0, rent = 0, edit = 0, maxCycle = 0, release = 0, refill = 0, drain = 0, dispose = 0;
        int hits = 0, rejected = 0, queued = 0;
        bool finalHit = false;
        double taskTotal = 0;
        int ready = 0;
        WarmPoolSnapshot snapshot = default;

        long freeBefore = volume.AvailableFreeSpace, freeMin = freeBefore;
        void Sample() => freeMin = Math.Min(freeMin, volume.AvailableFreeSpace);

        var wall = Stopwatch.StartNew();
        var timer = new Stopwatch();
        double Split() { timer.Stop(); return timer.Elapsed.TotalMilliseconds; }

        var pool = new WarmPool(store, Branch, options);
        try
        {
            Sample();
            if (c.Strategy == "explicit")
            {
                timer.Restart();
                var warm = await pool.WarmAsync(c.Capacity);
                prepare = Split();
                if (!warm.Warmed || warm.Built != c.Capacity || warm.Ready != c.Capacity)
                    throw new InvalidDataException($"Warm-up built {warm.Built} and left {warm.Ready} of {c.Capacity} entries ready.");
                Sample();
            }

            for (int task = 0; task < c.Tasks; task++)
            {
                timer.Restart();
                using var lease = await pool.RentAsync(work, c.Strategy != "cold");
                rent += Split();
                if (lease.FromWarmPool) hits++;
                if (c.Strategy == "cold" && lease.FromWarmPool) throw new InvalidDataException("A cold rent came from the pool.");
                var head = store.Head(Branch);
                if (lease.Workspace.Current != head || lease.Workspace.Base != head)
                    throw new InvalidDataException("The rented workspace is not based on the observed head.");
                Verify(work, store, head, "rent");
                Sample();

                timer.Restart();
                File.WriteAllText(Path.Combine(work, "d0", "f0"), $"edit-{task}");
                var checkpoint = lease.Workspace.Checkpoint();
                if (c.AdvanceHead && !store.Publish(lease.Workspace, Branch, head).Published)
                    throw new InvalidDataException("Publish lost the branch head.");
                double cycle = Split();
                edit += cycle;
                maxCycle = Math.Max(maxCycle, cycle);
                if (checkpoint.ChangedPaths != 1)
                    throw new InvalidDataException($"Expected one changed path, got {checkpoint.ChangedPaths}.");
                Verify(work, store, lease.Workspace.Current, "checkpoint");
                if (c.AdvanceHead && store.Head(Branch) != lease.Workspace.Current)
                    throw new InvalidDataException("The branch head did not follow the published checkpoint.");

                timer.Restart();
                if (c.Strategy == "explicit")
                {
                    if (!lease.ReturnForReuse()) rejected++;
                }
                else if (c.DeferredRecycle)
                {
                    if (lease.Workspace.DestroyDeferred().Queued) queued++;
                }
                else lease.Workspace.Destroy();
                release += Split();
                Sample();
                if (Directory.Exists(work)) throw new IOException("The release left the workspace path behind.");
            }

            // First preparation through the last recycle, before any closing maintenance.
            taskTotal = prepare + rent + edit + release;

            if (c.Strategy != "cold")
            {
                timer.Restart();
                await FillAsync(pool, c.Capacity);
                refill = Split();
                Sample();
            }

            timer.Restart();
            var errors = await store.DrainReclaimsAsync();
            drain = Split();
            if (errors.Count != 0) throw new InvalidDataException("Deferred reclaims did not drain: " + string.Join("; ", errors));
            string trash = Path.Combine(store.Root, "reclaims");
            if (Directory.Exists(trash) && Directory.EnumerateFiles(trash, "*.json").Any())
                throw new InvalidDataException("The reclaim queue still holds records after draining.");
            if (c.DeferredRecycle && queued == 0) throw new InvalidDataException("No deferred reclaim was queued.");
            Sample();

            ready = pool.ReadyCount;
            snapshot = pool.Snapshot();

            // One more tenant on the settled pool: the tree must equal the head and the directory must be clean.
            using (var next = await pool.RentAsync(work, c.Strategy != "cold"))
            {
                finalHit = next.FromWarmPool;
                Verify(work, store, store.Head(Branch), "final rent");
                next.Workspace.Destroy();
            }
            if (Directory.Exists(work)) throw new IOException("The final rent left its workspace behind.");

            timer.Restart();
            pool.Dispose();
            dispose = Split();
            Sample();
        }
        finally
        {
            pool.Dispose();
        }
        wall.Stop();
        long freeAfter = volume.AvailableFreeSpace;
        freeMin = Math.Min(freeMin, freeAfter);

        return string.Join(",", new[]
        {
            c.Tasks.ToString(CultureInfo.InvariantCulture),
            c.Capacity.ToString(CultureInfo.InvariantCulture),
            c.Head,
            c.Strategy,
            c.Strategy == "explicit" ? "sync" : c.DeferredRecycle ? "deferred" : "sync",
            hits.ToString(CultureInfo.InvariantCulture),
            Math.Round((double)hits / c.Tasks, 3).ToString("0.###", CultureInfo.InvariantCulture),
            finalHit ? "True" : "False",
            rejected.ToString(CultureInfo.InvariantCulture),
            queued.ToString(CultureInfo.InvariantCulture),
            snapshot.ColdRents.ToString(CultureInfo.InvariantCulture),
            snapshot.Built.ToString(CultureInfo.InvariantCulture),
            snapshot.Advanced.ToString(CultureInfo.InvariantCulture),
            snapshot.Evicted.ToString(CultureInfo.InvariantCulture),
            Ms(prepare), Ms(rent), Ms(edit), Ms(maxCycle), Ms(release), Ms(taskTotal),
            Ms(refill), Ms(drain), Ms(dispose), Ms(wall.Elapsed.TotalMilliseconds),
            ready.ToString(CultureInfo.InvariantCulture),
            store.Manifest(store.Head(Branch)).LogicalBytes.ToString(CultureInfo.InvariantCulture),
            freeBefore.ToString(CultureInfo.InvariantCulture),
            freeMin.ToString(CultureInfo.InvariantCulture),
            freeAfter.ToString(CultureInfo.InvariantCulture),
            (freeBefore - freeMin).ToString(CultureInfo.InvariantCulture),
            "True",
        });
    }

    private static string Ms(double value) => Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Waits until the pool is full again and times the real build and roll forward work.</summary>
    private static async Task FillAsync(WarmPool pool, int capacity)
    {
        var deadline = Stopwatch.StartNew();
        for (int attempt = 0; ; attempt++)
        {
            if (pool.ReadyCount >= capacity) return;
            var report = await pool.WarmAsync(capacity);
            if (report.Skipped) throw new InvalidDataException("The refill was skipped: " + report.Reason);
            var settle = Stopwatch.StartNew();
            while (pool.ReadyCount < capacity && settle.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            if (pool.ReadyCount >= capacity) return;
            if (attempt >= 3 || deadline.Elapsed > TimeSpan.FromSeconds(60))
                throw new TimeoutException($"The pool holds {pool.ReadyCount} of {capacity} entries.");
        }
    }

    /// <summary>Independent full scan of the working tree against one stored generation.</summary>
    private static void Verify(string work, SnapshotStore store, GenerationId expected, string step)
    {
        string want = store.Manifest(expected).RootHash ?? throw new InvalidDataException("The generation has no root hash.");
        string got = ReFS.CaptureManifest(work, hashContents: true).RootHash ?? string.Empty;
        if (got != want) throw new InvalidDataException($"{step}: tree {got} does not match generation {want}.");
    }
}
