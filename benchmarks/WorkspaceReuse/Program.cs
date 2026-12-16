using FuFuReFS;
using FuFuReFS.Store;
using System.Diagnostics;
using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
// Multi-tenant amortization matrix. Everything else in this file stays the single-round probe.
if (args.Length > 0 && args[0] == "--logical")
    return WorkspaceReuse.LogicalChanges.Run(args[1..]);
if (args.Length > 0 && args[0] == "--deferred")
    return await WorkspaceReuse.Deferred.Run(args[1..]);
if (args.Length == 5 && args[0] == "--import-side")
    return WorkspaceReuse.Sharing.ImportSide(args[1..]);
if (args.Length > 0 && args[0] == "--sharing")
    return WorkspaceReuse.Sharing.Run(args[1..]);
if (args.Length > 0 && args[0] == "--pressure")
    return WorkspaceReuse.Pressure.Run(args[1..]);
if (args.Length > 0 && args[0] == "--cycles")
    return await WorkspaceReuse.Cycles.RunAsync(args[1..]);
if (args.Length > 0 && args[0] == "--repeat")
    return await WorkspaceReuse.Repeat.RunAsync(args[1..]);
string parent = Path.GetFullPath(args.Single());
if (!ReFS.Probe(parent).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
string root = Directory.CreateDirectory(Path.Combine(parent, "reuse-" + Guid.NewGuid().ToString("N"))).FullName;
var volume = new DriveInfo(Path.GetPathRoot(root)!);
try
{
    string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
    string work = Path.Combine(root, "work");
    byte[] content = new byte[1024];
    for (int i = 0; i < 10000; i++)
    {
        if (i % 100 == 0) Directory.CreateDirectory(Path.Combine(source, $"d{i / 100}"));
        BitConverter.TryWriteBytes(content, i);
        File.WriteAllBytes(Path.Combine(source, $"d{i / 100}", $"f{i}"), content);
    }
    var store = SnapshotStore.Open(Path.Combine(root, "store"));
    var seed = store.Initialize("main", source);
    string baseline = store.Manifest(seed).RootHash!;
    Console.WriteLine("shape,mode,hit,prepare_ms,open_ms,edit_commit_ms,max_cycle_ms,release_ms,drain_ms,refill_ms,total_ms,free_before_release,free_after_release,free_after_drain,queued,reused,verified");
    foreach (string shape in new[] { "T4", "W2" })
    foreach (string mode in new[] { "cold", "deferred", "hit", "empty" })
    {
        using var pool = new WarmPool(store, "main", new() { Capacity = 1, AutoRefill = false });
        var timer = Stopwatch.StartNew();
        double Split() { double elapsed = timer.Elapsed.TotalMilliseconds; timer.Restart(); return elapsed; }
        double prepare = 0;
        if (mode == "hit")
        {
            await pool.WarmAsync();
            prepare = Split();
        }
        timer.Restart();
        using var lease = await pool.RentAsync(work, mode is "hit" or "empty");
        double open = Split();
        if (lease.FromWarmPool != (mode == "hit") || ReFS.CaptureManifest(work, true).RootHash != baseline)
            throw new InvalidDataException("Invalid initial tree or rent path");
        double edits = 0, max = 0;
        for (int cycle = 0; cycle < (shape == "W2" ? 20 : 1); cycle++)
        {
            timer.Restart();
            for (int i = 0; i < (shape == "W2" ? 1 : 10); i++)
                File.WriteAllText(Path.Combine(work, "d0", $"f{i}"), $"edit-{cycle}");
            var report = lease.Workspace.Checkpoint();
            double elapsed = Split();
            edits += elapsed;
            max = Math.Max(elapsed, max);
            if (report.ChangedPaths != (shape == "W2" ? 1 : 10)) throw new InvalidDataException("Change count");
        }
        if (store.Manifest(lease.Workspace.Current).RootHash != ReFS.CaptureManifest(work, true).RootHash)
            throw new InvalidDataException("Checkpoint mismatch");
        bool queued = false, reused = false;
        long before = volume.AvailableFreeSpace;
        timer.Restart();
        if (mode == "deferred") queued = lease.Workspace.DestroyDeferred().Queued;
        else if (mode is "hit" or "empty") reused = lease.ReturnForReuse();
        else lease.Workspace.Destroy();
        double release = Split();
        long after = volume.AvailableFreeSpace;
        if (Directory.Exists(work) || queued != (mode == "deferred")) throw new IOException("Release failed");
        timer.Restart();
        if (queued && (await store.DrainReclaimsAsync()).Count != 0) throw new IOException("Drain failed");
        double drain = queued ? Split() : 0;
        long final = volume.AvailableFreeSpace;
        timer.Restart();
        double refill = 0;
        if (mode is "hit" or "empty" && !reused)
        {
            await pool.WarmAsync();
            refill = Split();
        }
        if (mode is "hit" or "empty")
        {
            using var next = await pool.RentAsync(work);
            if (!next.FromWarmPool || ReFS.CaptureManifest(work, true).RootHash != baseline)
                throw new InvalidDataException("Contaminated next rent");
            next.Workspace.Destroy();
        }
        Console.WriteLine($"{shape},{mode},{lease.FromWarmPool},{prepare},{open},{edits},{max},{release},{drain},{refill},{prepare + open + edits + release + drain + refill},{before},{after},{final},{queued},{reused},True");
    }
}
finally { ReFS.DeleteDirectory(root); }
return 0;
