using System.Diagnostics;
using FuFuReFS;
using FuFuReFS.Store;

namespace WorkspaceReuse;

// No pool or background cleanup. Two independent physical trees, same content distribution,
// different names. Every route uses its own new store, both imports and complete cold forks.
internal static class Sharing
{
    internal static int Run(string[] args)
    {
        bool cross = args.Length == 6 && args[5] == "cross";
        if (!cross && args.Length != 5 || !ReFS.Probe(args[0]).SupportsBlockCloning ||
            !int.TryParse(args[1], out int files) || files is < 100 or > 100_000 ||
            !int.TryParse(args[2], out int distinct) || distinct < 1 || distinct > 2 * files ||
            !int.TryParse(args[3], out int forks) || forks is < 2 or > 20 ||
            !int.TryParse(args[4], out int rounds) || rounds is < 1 or > 10)
            throw new ArgumentException("--sharing <ReFS parent> <files> <distinct 1KiB contents> <forks> <rounds> [cross]");
        var root = Directory.CreateDirectory(Path.Combine(args[0], "ff-share-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string[] inputs = [Path.Combine(root, "a"), Path.Combine(root, "b")];
            byte[] data = new byte[1024];
            for (int side = 0; side < inputs.Length; side++)
                for (int i = 0; i < files; i++)
                {
                    string parent = Path.Combine(inputs[side], $"d{i / 100}");
                    if (i % 100 == 0) Directory.CreateDirectory(parent);
                    int offset = distinct > files && side == 1 ? files : 0;
                    BitConverter.TryWriteBytes(data, (i + offset) % distinct);
                    File.WriteAllBytes(Path.Combine(parent, $"f{side}-{i}"), data);
                }
            var expected = inputs.Select(x => ReFS.CaptureManifest(x, true).RootHash).ToArray();
            (string Name, int Limit, long ReadBytes)[] routes =
                [("off", 0, 0), ("owners", files, 0), ("read", files, files * 1024L), ("tight", 128, 32 * 1024L)];
            if (cross) routes = [("off", 0, 0), ("local", files, files * 1024L), ("disk", files, files * 1024L), ("tight", 128, 32 * 1024L)];
            Console.WriteLine("round,route,files,distinct,forks,import_a_ms,import_b_ms,first_ms,fork_total_ms,destroy_ms,cleanup_ms,work_ms,verify_ms,wall_ms,store_files,payload_bytes,staged_bytes,read_hash_bytes,allocated_bytes,verified" +
                (cross ? ",hint_bytes,hint_save_ms,child_load_ms,child_save_ms,child_allocated" : ""));
            for (int r = 0; r < rounds; r++)
                for (int j = 0; j < routes.Length; j++)
                {
                    var route = routes[(r + j) % routes.Length];
                    string path = Path.Combine(root, $"{route.Name}-{r}");
                    long before = GC.GetTotalAllocatedBytes(true);
                    var clock = Stopwatch.StartNew();
                    bool persist = cross && route.Name is "disk" or "tight";
                    var store = SnapshotStore.Open(path, new() { SharedSmallFileEntries = route.Limit, PersistSmallFileHints = persist,
                        SharedSmallFileReadBytes = route.ReadBytes, CollectTimings = true });
                    var a = store.Initialize("a", inputs[0]);
                    double initA = clock.Elapsed.TotalMilliseconds;
                    var child = cross ? ImportChild(path, inputs[1], route.Limit, persist) : null;
                    var b = cross ? store.Head("b") : store.Initialize("b", inputs[1]);
                    double initB = clock.Elapsed.TotalMilliseconds - initA;
                    var timings = store.TakeTimings();
                    long staged = timings.Where(t => t.Phase == StorePhase.Save).Sum(t => t.CopiedBytes) + (child?.Staged ?? 0);
                    double save = timings.Where(t => t.Phase == StorePhase.SaveSmallHints).Sum(t => t.WallTime.TotalMilliseconds);
                    var catalog = new FileInfo(Path.Combine(path, "locks", "small-owners.bin"));
                    long hintBytes = cross && catalog.Exists ? catalog.Length : 0;
                    double verify = 0, first = 0, open = 0, close = 0;
                    for (int n = 0; n < forks; n++)
                    {
                        int side = n % 2;
                        long mark = Stopwatch.GetTimestamp();
                        using var w = store.Fork(side == 0 ? a : b, Path.Combine(root, "work"));
                        double ms = Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
                        if (n == 0) first = ms;
                        open += ms;
                        mark = Stopwatch.GetTimestamp();
                        if (ReFS.CaptureManifest(w.Root, true).RootHash != expected[side]) throw new InvalidDataException("Wrong materialization");
                        verify += Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
                        mark = Stopwatch.GetTimestamp();
                        w.Destroy();
                        close += Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
                    }
                    long hash = store.TakeTimings().Where(t => t.Phase == StorePhase.Apply).Sum(t => t.HashedBytes);
                    long audit = Stopwatch.GetTimestamp();
                    var payloads = Directory.EnumerateDirectories(Path.Combine(path, "generations"))
                        .Select(dir => Path.Combine(dir, "files")).Where(Directory.Exists)
                        .SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                        .Select(file => new FileInfo(file).Length).ToArray();
                    long logical = payloads.Sum();
                    // With a partial catalog the retained hashes depend on directory enumeration order.
                    int min = route.Limit == 0 ? 2 * files : distinct, max = route.Limit >= Math.Min(files, distinct) ? distinct : 2 * files;
                    if (cross && route.Name == "local") min = max = 2 * Math.Min(distinct, files);
                    if (cross && persist && hintBytes == 0) throw new InvalidDataException("Missing cross-process catalog");
                    if (distinct >= files && hash != 0) throw new InvalidDataException("Single-use owner was cached");
                    if (payloads.Length < min || payloads.Length > max || logical != 1024L * payloads.Length || staged != logical)
                        throw new InvalidDataException($"Expected {min}..{max} payloads, found {payloads.Length}, logical {logical}, staged {staged}");
                    verify += Stopwatch.GetElapsedTime(audit).TotalMilliseconds;
                    long cleanup = Stopwatch.GetTimestamp();
                    ReFS.DeleteDirectory(path);
                    double clean = Stopwatch.GetElapsedTime(cleanup).TotalMilliseconds;
                    double wall = clock.Elapsed.TotalMilliseconds;
                    long allocated = GC.GetTotalAllocatedBytes(true) - before;
                    Console.WriteLine($"{r},{route.Name},{files},{distinct},{forks},{initA:F3},{initB:F3},{first:F3},{open:F3},{close:F3}," +
                        $"{clean:F3},{wall - verify:F3},{verify:F3},{wall:F3},{payloads.Length},{logical},{staged},{hash},{allocated},True" +
                        (child == null ? "" : $",{hintBytes},{save:F3},{child.Load:F3},{child.Save:F3},{child.Allocated}"));
                }
            return 0;
        }
        finally { ReFS.DeleteDirectory(root); }
    }

    private sealed record Import(long Staged, double Load, double Save, long Allocated);
    private static Import ImportChild(string path, string source, int limit, bool persist)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string arg in new[] { typeof(Sharing).Assembly.Location, "--import-side", path, source, limit.ToString(), persist.ToString() })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Import subprocess failed");
        return System.Text.Json.JsonSerializer.Deserialize<Import>(output) ?? throw new InvalidDataException();
    }

    internal static int ImportSide(string[] args)
    {
        long start = GC.GetTotalAllocatedBytes(true);
        var store = SnapshotStore.Open(args[0], new() { SharedSmallFileEntries = int.Parse(args[2]),
            PersistSmallFileHints = bool.Parse(args[3]), CollectTimings = true });
        store.Initialize("b", args[1]);
        var stats = store.TakeTimings();
        double Time(StorePhase phase) => stats.Where(t => t.Phase == phase).Sum(t => t.WallTime.TotalMilliseconds);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new Import(
            stats.Where(t => t.Phase == StorePhase.Save).Sum(t => t.CopiedBytes), Time(StorePhase.LoadSmallHints),
            Time(StorePhase.SaveSmallHints), GC.GetTotalAllocatedBytes(true) - start)));
        return 0;
    }
}
