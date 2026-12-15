using System.Diagnostics;
using System.Globalization;
using FuFuReFS;
using FuFuReFS.Store;

namespace WorkspaceReuse;

// No WarmAsync, deferred deletes or discarded samples. Each case gets the same immutable seed, a fresh
// store handle, a new branch and an empty pool. Charge the last idle tree's deletion to its own case.
internal static class Cycles
{
    private const string Header = "round,route,mode,files,bytes,dirty,cycles,hits,rejected,built,first_ms,next_avg_ms," +
        "edit_ms,release_ms,dispose_ms,work_ms,verify_ms,wall_ms,repaired,removed,retained,rescans,release_scan_ms,release_scan_hash_bytes," +
        "bind_records,bind_fallback,incremental,checkpoint_hashed,park_ms,unpark_ms,rebind_ms,binding_ms,repair_verify_ms,repair_verify_bytes,verified";

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args.Length % 2 == 0) throw new ArgumentException(
            "--cycles <ReFS parent> [--files 10000] [--bytes 1024] [--dirty 10] [--count 5] [--rounds 3] " +
            "[--modes discard,publish,namespace,rename,clean] [--routes cold,explicit,reuse,auto,fixed] [--out results.csv]");
        int files = 10_000, bytes = 1024, dirty = 10, count = 5, rounds = 3;
        string[] routes = ["cold", "explicit", "reuse"], modes = ["discard", "publish", "namespace"];
        string? output = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            switch (args[i])
            {
                case "--files": files = int.Parse(value); break;
                case "--bytes": bytes = int.Parse(value); break;
                case "--dirty": dirty = int.Parse(value); break;
                case "--count": count = int.Parse(value); break;
                case "--rounds": rounds = int.Parse(value); break;
                case "--modes": modes = value.Split(','); break;
                case "--routes": routes = value.Split(','); break;
                case "--out": output = Path.GetFullPath(value); break;
                default: throw new ArgumentException("Unknown option " + args[i]);
            }
        }
        if (files < 1 || dirty < 1 || dirty > files || count < 2 || rounds < 1 || bytes < 8 ||
            routes.Any(r => r is not ("cold" or "explicit" or "reuse" or "auto" or "fixed")) ||
            modes.Any(m => m is not ("discard" or "publish" or "namespace" or "rename" or "clean")))
            throw new ArgumentException("Invalid cycle settings");
        if (modes.Length > 1 && modes.Contains("rename")) throw new ArgumentException("Run rename separately: its fixture has one additional directory level.");
        if (!ReFS.Probe(args[0]).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
        if (output != null) Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var csv = output == null ? null : new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
        void Emit(string row) { Console.WriteLine(row); csv?.WriteLine(row); csv?.Flush(); }
        string root = Directory.CreateDirectory(Path.Combine(args[0], "ff-cycles-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            bool nested = modes.Contains("rename");
            string data = nested ? Path.Combine(source, "tree") : source;
            byte[] payload = new byte[bytes];
            for (int i = 0; i < files; i++)
            {
                if (i % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(Name(data, i))!);
                BitConverter.TryWriteBytes(payload, i);
                File.WriteAllBytes(Name(data, i), payload);
            }
            var oracle = SnapshotStore.Open(Path.Combine(root, "store"), new() { CollectTimings = true });
            var import = Stopwatch.StartNew();
            var seed = oracle.Initialize("seed", source);
            import.Stop();
            var initial = oracle.TakeTimings().SingleOrDefault(t => t.Phase == StorePhase.Save);
            Console.Error.WriteLine($"Shared seed: {import.Elapsed.TotalMilliseconds:F3} ms, saves={initial?.Calls}, " +
                $"saved_bytes={initial?.CopiedBytes + initial?.ClonedBytes}, fallback={initial?.LastFallbackReason ?? "none"}");
            Emit(Header);
            for (int round = 0; round < rounds; round++)
            foreach (var mode in modes)
            for (int j = 0; j < routes.Length; j++)
            {
                string route = routes[(j + round) % routes.Length];
                string branch = $"b-{round}-{mode}-{j}";
                oracle.CreateBranch(branch, seed);
                var store = SnapshotStore.Open(oracle.Root, new() { CollectTimings = true });
                string stats = await RunCase(store, oracle, Path.Combine(root, "work"), branch, route, mode, count, dirty, payload);
                Emit($"{round + 1},{route},{mode},{files},{bytes},{dirty},{count},{stats}");
            }
            return 0;
        }
        finally { ReFS.DeleteDirectory(root); }
    }

    private static string Name(string root, int i) => Path.Combine(root, $"d{i / 100}", $"f{i}");

    private static async Task<string> RunCase(SnapshotStore store, SnapshotStore oracle, string path, string branch,
        string route, string mode, int count, int dirty, byte[] payload)
    {
        double first = 0, next = 0, edit = 0, release = 0, verify = 0, scan = 0;
        int rejected = 0;
        double park = 0, unpark = 0, rebind = 0, binding = 0, repairCheck = 0;
        long repairBytes = 0;
        long hashed = 0, bindRecords = 0, checkpointHashed = 0;
        int incremental = 0;
        var fallbacks = new List<string>();
        var watch = Stopwatch.StartNew();
        var options = new WarmPoolOptions { Capacity = 1, AutoRefill = route == "auto" };
        using var pool = route switch
        {
            "cold" => null,
            "reuse" or "fixed" => store.EnableWorkspaceReuse(branch, options),
            _ => new WarmPool(store, branch, options)
        };
        Workspace? handedOff = null;
        for (int cycle = 0; cycle < count; cycle++)
        {
            var timer = Stopwatch.StartNew();
            using var lease = route is "explicit" or "auto" ? await pool!.RentAsync(path) : null;
            using var ws = handedOff ?? lease?.Workspace ?? store.Fork(branch, path);
            handedOff = null;
            if (cycle == 0) first = timer.Elapsed.TotalMilliseconds;
            else next += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            if (ws.Current != oracle.Head(branch) || ws.Base != ws.Current ||
                ReFS.CaptureManifest(path, hashContents: true).RootHash != oracle.Manifest(ws.Current).RootHash)
                throw new InvalidDataException($"{route}/{mode} tree mismatch at cycle {cycle}");
            verify += timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            // The final cycle is a real consumer of the last returned tree, not an uncharged extra probe.
            if (cycle < count - 1 && mode != "clean")
            {
                Edit(path, mode, dirty, payload, cycle);
                var saved = ws.Checkpoint();
                if (saved.Incremental) incremental++;
                checkpointHashed += saved.HashedFiles;
                if (saved.ChangedPaths < 1 || (mode is "publish" or "discard" && saved.ChangedPaths != dirty) ||
                    (mode == "publish" && !store.Publish(ws, branch, ws.Base).Published))
                    throw new InvalidDataException("Missing checkpoint or publish");
            }
            edit += timer.Elapsed.TotalMilliseconds;
            foreach (var phase in store.TakeTimings())
            {
                if (phase.Phase == StorePhase.MoveFromPool) unpark += phase.WallTime.TotalMilliseconds;
                if (phase.Phase == StorePhase.BindRecycled) rebind += phase.WallTime.TotalMilliseconds;
                if (phase.Phase == StorePhase.WriteBinding) binding += phase.WallTime.TotalMilliseconds;
                if (phase.Phase != StorePhase.BindFork) continue;
                bindRecords += phase.JournalRecords;
                if (phase.LastFallbackReason is { } reason) fallbacks.Add(reason.Replace(',', ';').ReplaceLineEndings(" "));
            }
            timer.Restart();
            if (route == "fixed" && cycle < count - 1)
            {
                // One indivisible operation: charge both cleanup and re-issue to the next delivery.
                handedOff = ws.Refork();
                next += timer.Elapsed.TotalMilliseconds;
            }
            else
            {
                if (route == "fixed") pool!.Dispose(); // Last task pays synchronous permanent removal.
                if (route == "explicit") { if (!lease!.ReturnForReuse()) rejected++; }
                else ws.Destroy();
                release += timer.Elapsed.TotalMilliseconds;
                if (Directory.Exists(path)) throw new IOException("Synchronous release left a workspace");
            }
            foreach (var phase in store.TakeTimings())
            {
                if (phase.Phase == StorePhase.MoveToPool) park += phase.WallTime.TotalMilliseconds;
                if (phase.Phase == StorePhase.BindRecycled) rebind += phase.WallTime.TotalMilliseconds;
                if (phase.Phase == StorePhase.WriteBinding) binding += phase.WallTime.TotalMilliseconds;
                if (phase.Phase == StorePhase.RepairVerification)
                {
                    repairCheck += phase.WallTime.TotalMilliseconds;
                    repairBytes += phase.HashedBytes;
                }
                if (phase.Phase != StorePhase.Scan) continue;
                scan += phase.WallTime.TotalMilliseconds;
                hashed += phase.HashedBytes;
            }
        }
        var close = Stopwatch.StartNew();
        pool?.Dispose();
        double dispose = close.Elapsed.TotalMilliseconds;
        double wall = watch.Elapsed.TotalMilliseconds;
        var s = pool?.Snapshot() ?? default;
        if (Directory.Exists(store.Root + ".warm") && Directory.EnumerateDirectories(store.Root + ".warm").Any())
            throw new IOException("Private entries remain after final disposal");
        string Ms(double v) => v.ToString("F3", CultureInfo.InvariantCulture);
        return $"{s.Adopted + s.Reforked},{rejected + s.RecycleMisses},{s.Built},{Ms(first)},{Ms(next / (count - 1))}," +
            $"{Ms(edit)},{Ms(release)},{Ms(dispose)},{Ms(wall - verify)},{Ms(verify)},{Ms(wall)}," +
            $"{s.RepairedFiles},{s.RemovedFiles},{s.RetainedFiles},{s.RescannedDirectories},{Ms(scan)},{hashed}," +
            $"{bindRecords},{string.Join('|', fallbacks)},{incremental},{checkpointHashed},{Ms(park)},{Ms(unpark)}," +
            $"{Ms(rebind)},{Ms(binding)},{Ms(repairCheck)},{repairBytes},True";
    }

    private static void Edit(string path, string mode, int dirty, byte[] payload, int cycle)
    {
        if (mode == "rename")
        {
            // Move the entire fixture, not one 100-file leaf. Also change a file below the moved root.
            Directory.Move(Path.Combine(path, "tree"), Path.Combine(path, "renamed"));
            File.WriteAllText(Path.Combine(path, "renamed", "d0", "f0"), "temporary");
            return;
        }
        if (mode == "namespace") Directory.CreateDirectory(Path.Combine(path, "scratch"));
        for (int i = 0; i < dirty; i++)
        {
            BitConverter.TryWriteBytes(payload, i);
            BitConverter.TryWriteBytes(payload.AsSpan(4), cycle + 1);
            if (mode == "namespace")
            {
                File.Delete(Name(path, i));
                File.WriteAllBytes(Path.Combine(path, "scratch", $"tmp{i}"), payload);
            }
            else File.WriteAllBytes(Name(path, i), payload);
        }
    }
}
