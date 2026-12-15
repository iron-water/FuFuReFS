using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

// One process per case, one fresh temporary tree. Times in milliseconds, byte counts in bytes.
if (args.Length is not (11 or 12)) throw new ArgumentException("parent scenario files bytes shape workers lanes dirty rounds cache mode [copyLimit]");
int copyLimit = args.Length == 12 ? int.Parse(args[11]) : 0;
string scenario = args[1], shape = args[4];
int files = int.Parse(args[2]), size = int.Parse(args[3]), workers = int.Parse(args[5]), lanes = int.Parse(args[6]),
    dirty = int.Parse(args[7]), rounds = int.Parse(args[8]), cache = int.Parse(args[9]);
var mode = Enum.Parse<CloneMode>(args[10]);
if (scenario is not ("clone" or "fleet" or "index" or "history" or "large") ||
    shape is not ("wide" or "flat" or "deep" or "mixed" or "pair" or "skew") || files is < 0 or > 1_000_000 || size is < 0 or > 536870912 ||
    lanes is < 1 or > 32 || workers is < 1 or > 64 || dirty < 0 || dirty > files || rounds is < 1 or > 100 || cache < 0 ||
    (lanes > 1 && scenario != "fleet") || scenario == "large" && (files != 1 || dirty != 1 || size < 8192) ||
    !Directory.Exists(args[0])) throw new ArgumentException("Invalid matrix configuration");
var clone = new CloneOptions { MaxParallelism = workers, Mode = mode, CollectTimings = true };
var options = new StoreOptions { CloneOptions = clone, CollectTimings = true, ReadIndexCacheEntries = cache, MaxCopyWorkers = copyLimit };
using var process = Process.GetCurrentProcess();
var wall = Stopwatch.StartNew();
var cpu = process.TotalProcessorTime;
long allocated = GC.GetTotalAllocatedBytes(true);
var root = Directory.CreateDirectory(Path.Combine(args[0], "ff-matrix-" + Guid.NewGuid().ToString("N"))).FullName;
var source = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
var db = Path.Combine(root, "db");
var rows = new List<object>();
var epoch = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
string Relative(int i) => Path.Combine(shape switch
{
    "flat" => "", "wide" => $"d{i / 100:D5}", "pair" => $"d{i % 2}", "skew" => i == 0 ? "a" : "b", "deep" => string.Concat(Enumerable.Repeat("d/", 50)) + i / 100,
    _ => $"src/pkg{i % 16}/lib/d{i / 256}"
}, $"f{i:D7}");
static double Since(long at) => Stopwatch.GetElapsedTime(at).TotalMilliseconds;
static long Mark() => Stopwatch.GetTimestamp();
static void Require(bool value, string reason) { if (!value) throw new InvalidDataException(reason); }
static object[] Phases(SnapshotStore s) => s.TakeTimings().Select(p => (object)new { name = p.Phase.ToString(), p.Calls,
    ms = p.WallTime.TotalMilliseconds, hash_ms = p.HashTime.TotalMilliseconds, p.HashedBytes, p.ClonedBytes,
    p.CopiedBytes, p.FallbackCount, p.JournalRecords, p.LastFallbackReason }).ToArray();
void Change(string directory, int round, int lane, bool restoreTime)
{
    for (int i = 0; i < dirty; i++)
    {
        var name = Path.Combine(directory, Relative((int)((long)i * files / dirty)));
        var time = File.GetLastWriteTimeUtc(name);
        using (var f = new FileStream(name, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            long offset = f.Length / 2;
            f.Position = offset;
            int current = f.ReadByte();
            f.Position = offset;
            f.WriteByte((byte)(current ^ (1 + lane)));
        }
        File.SetLastWriteTimeUtc(name, restoreTime ? time : epoch.AddDays(round + 1));
    }
}
string input = "";
double fixtureMs = 0, initializeMs = 0, cleanupMs = 0;
object[] setup = [];
try
{
    var buffer = new byte[Math.Min(size, 1 << 20)];
    new Random(7301).NextBytes(buffer);
    var folders = new HashSet<string>();
    for (int i = 0; i < files; i++)
    {
        string path = Path.Combine(source, Relative(i)), parent = Path.GetDirectoryName(path)!;
        if (folders.Add(parent)) Directory.CreateDirectory(parent);
        if (buffer.Length >= 4) BitConverter.TryWriteBytes(buffer, i);
        using (var f = File.Create(path))
            for (int n = 0; n < size; n += buffer.Length) f.Write(buffer, 0, Math.Min(buffer.Length, size - n));
        File.SetLastWriteTimeUtc(path, epoch);
    }
    input = ReFS.CaptureManifest(source, true).RootHash;
    fixtureMs = wall.Elapsed.TotalMilliseconds;
    if (scenario == "clone")
    {
        for (int r = 0; r < rounds; r++)
        {
            string path = Path.Combine(root, "work");
            long t = Mark();
            var result = ReFS.CloneDirectory(source, path, clone);
            double open = Since(t);
            t = Mark();
            Require(ReFS.CaptureManifest(path, true).RootHash == ReFS.CaptureManifest(source, true).RootHash, "clone");
            double verify = Since(t);
            t = Mark();
            Change(source, r, 0, false);
            double edit = Since(t);
            t = Mark();
            var synced = ReFS.SyncDirectory(source, path, clone);
            double sync = Since(t);
            t = Mark();
            Require(ReFS.CaptureManifest(path, true).RootHash == ReFS.CaptureManifest(source, true).RootHash, "sync");
            verify += Since(t);
            t = Mark();
            ReFS.DeleteDirectory(path, workers);
            double close = Since(t);
            Require(!Directory.Exists(path), "close");
            rows.Add(new { r, open, edit, sync, close, verify, result.ClonedBytes, result.CopiedBytes, result.ReferenceLimitFallbacks,
                sync_cloned = synced.ClonedBytes, sync_copied = synced.CopiedBytes, result.Timings });
        }
    }
    else
    {
        long t = Mark();
        var store = SnapshotStore.Open(db, options);
        var seed = store.Initialize("main", source);
        initializeMs = Since(t);
        setup = Phases(store);
        // Distinguish a reopened store from its second and subsequent uses. Keep OS file caches intact.
        t = Mark();
        store = SnapshotStore.Open(db, options);
        double reopen = Since(t);
        if (scenario == "index")
        {
            for (int r = 0; r < rounds; r++)
            {
                long bytes = GC.GetTotalAllocatedBytes(true);
                t = Mark();
                var manifest = store.Manifest(seed);
                double load = Since(t);
                t = Mark();
                Require(manifest.RootHash == input, "manifest");
                double hash = Since(t);
                t = Mark();
                if (files != 0)
                {
                    using var data = store.OpenRead(seed, Relative(files - 1));
                    Require(Convert.ToHexString(SHA256.HashData(data)) == manifest.GetEntry(Relative(files - 1))!.Sha256, "read");
                }
                double read = Since(t);
                rows.Add(new { r, reopen = r == 0 ? reopen : 0, load, hash, read, alloc = GC.GetTotalAllocatedBytes(true) - bytes, phases = Phases(store) });
            }
        }
        else if (scenario == "fleet")
        {
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = lanes };
            for (int r = 0; r < rounds; r++)
            {
                var work = new Workspace[lanes];
                var delivered = new double[lanes];
                var checkpoints = new Checkpoint[lanes];
                try
                {
                    t = Mark();
                    Parallel.For(0, lanes, parallel, i =>
                    {
                        work[i] = store.Fork(seed, Path.Combine(root, $"lane{i}"));
                        delivered[i] = Since(t);
                    });
                    double open = Since(t);
                    var phases = Phases(store);
                    t = Mark();
                    foreach (var w in work) Require(ReFS.CaptureManifest(w.Root, true).RootHash == input, "fork");
                    double verify = Since(t);
                    t = Mark();
                    Parallel.For(0, lanes, parallel, i => Change(work[i].Root, r, i, true));
                    double edit = Since(t);
                    t = Mark();
                    Parallel.For(0, lanes, parallel, i => checkpoints[i] = work[i].Checkpoint());
                    double commit = Since(t);
                    var write = Phases(store);
                    t = Mark();
                    var audit = SnapshotStore.Open(db);
                    foreach (var w in work) Require(audit.Manifest(w.Current).RootHash == ReFS.CaptureManifest(w.Root, true).RootHash, "checkpoint");
                    Require(checkpoints.All(c => c.ChangedPaths == dirty), "changes");
                    verify += Since(t);
                    t = Mark();
                    Parallel.For(0, lanes, parallel, i => work[i].Destroy());
                    double close = Since(t);
                    Require(work.All(w => !Directory.Exists(w.Root)), "release");
                    rows.Add(new { r, reopen = r == 0 ? reopen : 0, open, delivered, edit, commit, close, verify, phases, write,
                        incremental = checkpoints.Count(c => c.Incremental), hashed = checkpoints.Sum(c => c.HashedFiles) });
                }
                finally { foreach (var w in work) w?.Dispose(); }
            }
        }
        else
        {
            t = Mark();
            using var ws = store.Fork("main", Path.Combine(root, "work"));
            double open = Since(t);
            var phases = Phases(store);
            Require(ReFS.CaptureManifest(ws.Root, true).RootHash == input, "fork");
            var head = seed;
            for (int r = 0; r < rounds; r++)
            {
                t = Mark();
                Change(ws.Root, r, 0, true);
                double edit = Since(t);
                t = Mark();
                var cp = ws.Checkpoint();
                double commit = Since(t);
                t = Mark();
                var result = store.Publish(ws, "main", head);
                double publish = Since(t);
                Require(cp.ChangedPaths == dirty && result.Published && result.WorkspaceUpdateError == null && result.Head == cp.Id, "publish");
                head = cp.Id;
                rows.Add(new { r, edit, commit, publish, cp.Incremental, cp.HashedFiles, cp.JournalRecords, cp.ScannedDirectories, write = Phases(store) });
            }
            t = Mark();
            var expected = ReFS.CaptureManifest(ws.Root, true).RootHash;
            Require(SnapshotStore.Open(db).Manifest(head).RootHash == expected, "latest");
            double verify = Since(t);
            t = Mark();
            ws.Destroy();
            double close = Since(t);
            t = Mark();
            var backup = store.PlanBackup();
            double plan = Since(t);
            t = Mark();
            var gc = store.CollectGarbage(new() { CurrentOnly = true });
            double collect = Since(t);
            t = Mark();
            using var restored = SnapshotStore.Open(db).Fork("main", Path.Combine(root, "restored"));
            Require(ReFS.CaptureManifest(restored.Root, true).RootHash == expected, "after GC");
            restored.Destroy();
            rows.Add(new { lifecycle = true, reopen, open, phases, verify, close, plan, backup.UniqueBytes, collect, gc.ReclaimedBytes, restore = Since(t) });
        }
    }
}
finally
{
    long t = Mark();
    ReFS.DeleteDirectory(root);
    cleanupMs = Since(t);
}
Require(!Directory.Exists(root), "cleanup");
process.Refresh();
Console.WriteLine(JsonSerializer.Serialize(new { scenario, files, size, shape, workers, lanes, dirty, rounds, cache,
    mode = mode.ToString(), copyLimit, input, fixtureMs, initializeMs, setup, rows, cleanupMs, wall = wall.Elapsed.TotalMilliseconds,
    cpu = (process.TotalProcessorTime - cpu).TotalMilliseconds, peak = process.PeakWorkingSet64,
    allocated = GC.GetTotalAllocatedBytes(true) - allocated, verified = true }));
