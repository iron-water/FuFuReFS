using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FuFuReFS;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 4) throw new ArgumentException("Scale <refs|layer|layer-check|sweep|store|fanout|clone|namespace|dedup|burst> <parent> <counts> <rounds> [bytes] [width] [workers] [layerfs]");
string mode = args[0], parent = Path.GetFullPath(args[1]);
int rounds = int.Parse(args[3]), bytes = args.Length > 4 ? int.Parse(args[4]) : 1024;
int width = args.Length > 5 ? int.Parse(args[5]) : 100;
int workers = args.Length > 6 ? int.Parse(args[6]) : new CloneOptions().MaxParallelism;
bool layer = mode is "layer" or "layer-check";
if (width <= 0 || bytes < 8 || workers <= 0 || rounds <= 0 || !Directory.Exists(parent)) throw new ArgumentException();
if (layer ? !OperatingSystem.IsLinux() || args.Length < 8 : !ReFS.Probe(parent).SupportsBlockCloning) throw new NotSupportedException(parent);
string root = Path.Combine(parent, "ff-scale-" + Guid.NewGuid().ToString("N"));
if (OperatingSystem.IsLinux()) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
else Directory.CreateDirectory(root);
string src = Path.Combine(root, "src"), dst = Path.Combine(root, "work"), alt = Path.Combine(root, "out");
var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var opts = new CloneOptions { MaxParallelism = workers, CollectTimings = true };
byte[] expected = new byte[bytes], actual = new byte[bytes];
new Random(42).NextBytes(expected);
int count = 0, round = 0;
Console.Error.WriteLine($"{Environment.OSVersion} .NET {Environment.Version} CPU={Environment.ProcessorCount} {root}");
Console.WriteLine("mode,files,bytes,width,workers,round,stage,ms,allocated,scanned,compared,records,incremental,copied,cloned,creationMs,timestampMs,enumMs,copyMs,cloneMs");
bool success = false;
try
{
    if (layer) { Cli("home", "init"); Cli("store", "create", "bench"); }
    foreach (var n in args[2].Split(',').Select(int.Parse))
    {
        count = n;
        if (n < 100 || mode == "refs" && n < 10000) throw new ArgumentOutOfRangeException(nameof(args));
        round = -1;
        Measure("seed", Seed);
        switch (mode)
        {
            case "refs": Trees(); break;
            case "burst": Burst(); break;
            case "clone":
                for (round = 1; round <= rounds; round++)
                {
                    Clone("clone", opts);
                    Read(dst, 0, Math.Min(count, 100));
                    if (File.GetLastWriteTimeUtc(FileAt(dst, count - 1)) != stamp) throw new InvalidDataException("Timestamp mismatch");
                    Measure("delete", () => ReFS.DeleteDirectory(dst));
                }
                break;
            case "layer": Layer(); break;
            case "layer-check": LayerFeatures(); break;
            case "sweep": Sweep(); break;
            case "store": Store(); break;
#if !BASELINE
            case "namespace": NamespaceEdits(); break;
            case "dedup": Dedup(); break;
#endif
            case "fanout": Fanout(); break;
            default: throw new ArgumentException(mode);
        }
        ReFS.DeleteDirectory(src);
    }
    success = true;
}
finally
{
    if (!layer) ReFS.DeleteDirectory(root);
    else if (success)
    {
        Thread.Sleep(TimeSpan.FromSeconds(17));
        Cli("store", "remove", "bench");
        Directory.Delete(root, true);
    }
    else Console.Error.WriteLine("Check mounts before cleaning isolated root " + root);
}

string FileAt(string tree, int i) => Path.Combine(tree, $"d{i / width:D5}", $"f{i:D6}");
void Seed()
{
    Directory.CreateDirectory(src);
    Parallel.For(0, (count + width - 1) / width, new ParallelOptions { MaxDegreeOfParallelism = 8 }, d =>
    {
        var data = expected.ToArray();
        Directory.CreateDirectory(Path.Combine(src, $"d{d:D5}"));
        for (int i = d * width; i < Math.Min(count, (d + 1) * width); i++)
        {
            BitConverter.TryWriteBytes(data, (long)i);
            string path = FileAt(src, i);
            File.WriteAllBytes(path, data);
            File.SetLastWriteTimeUtc(path, stamp);
        }
    });
}
void Read(string tree, int start, int end)
{
    for (int i = start; i < end; i++)
    {
        string path = FileAt(tree, i);
        using var file = File.OpenRead(path);
        file.ReadExactly(actual);
        BitConverter.TryWriteBytes(expected, (long)i);
        if (file.Length != bytes || !actual.AsSpan().SequenceEqual(expected)) throw new InvalidDataException(path);
    }
}
void Edit(int edits, int mask)
{
    for (int j = 0; j < edits; j++)
    {
        int i = (int)((long)j * count / edits);
        using var s = File.Open(FileAt(dst, i), FileMode.Open, FileAccess.Write);
        s.WriteByte((byte)(i ^ mask));
    }
}
void Measure(string stage, Action action, Func<CloneReport>? report = null, Func<SyncReport>? sync = null)
{
    long memory = GC.GetTotalAllocatedBytes(true), start = Stopwatch.GetTimestamp();
    action();
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    long allocated = GC.GetTotalAllocatedBytes(true) - memory;
    var r = report?.Invoke(); var s = sync?.Invoke(); var t = r?.Timings ?? s?.Timings;
    Console.WriteLine($"{mode},{count},{bytes},{width},{workers},{round},{stage},{ms:F4},{allocated},{s?.DirectoriesScanned},{t?.BytesCompared},{s?.Tracking?.JournalRecords},{s?.Tracking?.Incremental},{r?.CopiedBytes ?? s?.CopiedBytes},{r?.ClonedBytes ?? s?.ClonedBytes},{t?.Creation.TotalMilliseconds:F3},{t?.Timestamps.TotalMilliseconds:F3},{t?.Enumeration.TotalMilliseconds:F3},{t?.PhysicalCopy.TotalMilliseconds:F3},{t?.BlockClone.TotalMilliseconds:F3}");
    if (s?.Tracking?.FallbackReason is string reason) Console.Error.WriteLine($"{stage}: {reason}");
}
void Clone(string stage, CloneOptions options)
{
    CloneReport report = default;
    Measure(stage, () => report = ReFS.CloneDirectory(src, dst, options), () => report);
    if (report.Files != count || report.ClonedBytes + report.CopiedBytes != (long)count * bytes) throw new InvalidDataException(report.ToString());
}
void Burst()
{
    var tracked = opts with { Tracker = new() };
    Clone("clone", opts);
    SyncReport result = default;
    Measure("index", () => result = ReFS.SyncDirectory(src, dst, tracked), sync: () => result);
    if (result.Files != 0 || tracked.Tracker.Cursor == null) throw new InvalidDataException(result.ToString());
    for (round = 1; round <= rounds; round++)
    {
        Measure("write100", () => Edit(100, 2));
        Measure("tracked100", () => result = ReFS.SyncDirectory(src, dst, tracked), sync: () => result);
        if (result.Files != 100 || result.Tracking?.Incremental != true) throw new InvalidDataException(result.ToString());
        for (int j = 0; j < 100; j++)
        {
            int i = (int)((long)j * count / 100);
            Read(dst, i, i + 1);
        }
    }
    Measure("verify", () => Read(dst, 0, count));
    ReFS.DeleteDirectory(dst);
}
void Trees()
{
    var tracked = opts with { Tracker = new() };
    for (round = 1; round <= rounds; round++)
    {
        Clone("clone", opts);
        Measure("read100", () => Read(dst, 0, 100));
        if (round == 1) Measure("readRest", () => Read(dst, 100, count));
        Sync("scan0", opts, 0);
        if (round == rounds) break;
        Measure("delete", () => ReFS.DeleteDirectory(dst));
    }
    Measure("subtree", () => ReFS.CloneDirectory(Path.Combine(src, "d00000"), alt, opts));
    ReadSubtree(alt);
    ReFS.DeleteDirectory(alt);
    Measure("filtered", () => ReFS.CloneDirectory(src, alt, opts with { Include = ["d00000/**"] }));
    Read(alt, 0, Math.Min(width, count));
    ReFS.DeleteDirectory(alt);
    Measure("manifest", () => ReFS.CaptureManifest(src));
    Sync("index", tracked, 0);
    for (round = 1; round <= 5; round++)
    {
        Sync("tracked0", tracked, 0);
        Measure("write1", () => Edit(1, 1));
        Sync("tracked1", tracked, 1);
        if (round <= 3)
        {
            Measure("write100", () => Edit(100, 2));
            Sync("tracked100", tracked, 100);
        }
    }
    round = 1;
    Measure("write10000", () => Edit(10000, 4));
    Sync("tracked10000", tracked, 10000);
    Measure("verify", () => Read(dst, 0, count));
    round = rounds;
    Measure("delete", () => ReFS.DeleteDirectory(dst));
    void Sync(string stage, CloneOptions options, int edits)
    {
        SyncReport report = default;
        Measure(stage, () => report = ReFS.SyncDirectory(src, dst, options), sync: () => report);
        if (report.Files != edits) throw new InvalidDataException(report.ToString());
    }
}
void ReadSubtree(string path)
{
    for (int i = 0; i < Math.Min(count, width); i++)
    {
        BitConverter.TryWriteBytes(expected, (long)i);
        if (!File.ReadAllBytes(Path.Combine(path, $"f{i:D6}")).AsSpan().SequenceEqual(expected)) throw new InvalidDataException(path);
    }
}
void Sweep()
{
    for (round = 1; round <= rounds; round++)
    {
        int[] levels = [2, 4, 8, 12, 16, 20];
        if (round % 2 == 0) Array.Reverse(levels);
        foreach (int w in levels)
        {
            Clone("workers" + w, opts with { MaxParallelism = w });
            Read(dst, 0, 100);
            Measure("delete" + w, () => ReFS.DeleteDirectory(dst, w));
        }
        foreach (var variant in new[] { ("noStamp", opts with { PreserveTimestamps = false }), ("physical", opts with { Mode = CloneMode.PhysicalCopy }) })
        {
            Clone(variant.Item1, variant.Item2);
            Read(dst, 0, 100);
            ReFS.DeleteDirectory(dst);
        }
    }
}
void Store()
{
    var store = new ContentStore(Path.Combine(root, "store"));
    string id = "";
    Measure("import", () => id = store.Import(src));
    Measure("reimport", () => { if (id != store.Import(src)) throw new InvalidDataException(); });
    for (round = 1; round <= rounds; round++)
    {
        CloneReport r = default;
        Measure("restore", () => r = store.Materialize(id, dst, opts), () => r);
        Read(dst, 0, count);
        ReFS.DeleteDirectory(dst);
    }
#if !BASELINE
    round = 1;
    ContentStore.TreeView view = null!;
    Measure("openTree", () => view = store.OpenTree(id));
    if (view.Manifest.FileCount != count || view.Manifest.LogicalBytes != (long)count * bytes) throw new InvalidDataException();
    for (round = 1; round <= rounds; round++)
    {
        Measure("direct100", () =>
        {
            for (int i = 0; i < 100; i++)
            {
                using var stream = view.OpenRead(FileAt("", i));
                stream.ReadExactly(actual);
                BitConverter.TryWriteBytes(expected, (long)i);
                if (stream.Length != bytes || !actual.AsSpan().SequenceEqual(expected)) throw new InvalidDataException();
            }
        });
        Measure("filteredStore", () => view.Materialize(dst, opts with { Include = ["d00000/**"] }));
        Read(dst, 0, Math.Min(width, count));
        ReFS.DeleteDirectory(dst);
    }
    Measure("verifyStore", () => { if (store.Verify(id) != count) throw new InvalidDataException(); });
#endif
    store.Remove(id);
    Measure("gc", () => { if (store.CollectGarbage() != count) throw new InvalidDataException(); });
}
#if !BASELINE
void NamespaceEdits()
{
    foreach (bool named in new[] { false, true })
    {
        string prefix = named ? "named" : "ordinary";
        var tracking = opts with { Tracker = new SyncTracker { UseJournalNames = named } };
        round = 0;
        Sync("Initial", count, 0);
        for (round = 1; round <= rounds; round++)
        {
            string old = FileAt(src, 0), moved = old + ".new";
            File.Move(old, moved);
            File.WriteAllText(old, "temporary");
            Sync("RenameReuse", 2, 0);
            if (File.ReadAllText(FileAt(dst, 0)) != "temporary" || !File.Exists(FileAt(dst, 0) + ".new")) throw new InvalidDataException();
            File.Delete(old);
            File.Move(moved, old);
            Sync("RenameBack", 1, 1);
            File.WriteAllText(FileAt(dst, 1) + ".extra", "extra");
            Sync("Extra", 0, 1);
            Read(dst, 0, 2);
        }
        Read(dst, 0, count);
        ReFS.DeleteDirectory(dst);
        void Sync(string kind, int writes, int deletes)
        {
            SyncReport r = default;
            Measure(prefix + kind, () => r = ReFS.SyncDirectory(src, dst, tracking), sync: () => r);
            Console.Error.WriteLine($"{prefix}{kind}: named={r.Tracking?.UsedNamedJournal} targets={r.Tracking?.TargetedFiles} fullParents={r.Tracking?.ParentRescans}");
            if (r.Files != writes || r.DeletedFiles != deletes) throw new InvalidDataException(r.ToString());
        }
    }
}
void Dedup()
{
    var store = new ContentStore(Path.Combine(root, "store"));
    string first = "", second = "";
    Measure("importUnique", () => first = store.Import(src));
    int edits = count / 10;
    for (int i = 0; i < edits; i++)
    {
        using var stream = File.Open(FileAt(src, i), FileMode.Open, FileAccess.Write);
        stream.Position = bytes - 1;
        stream.WriteByte((byte)~expected[^1]);
    }
    Measure("importShared", () => second = store.Import(src));
    var refs = store.GetReferenceCounts();
    if (refs.Count != count + edits || refs.Values.Count(n => n == 2) != count - edits) throw new InvalidDataException();
    Console.Error.WriteLine($"refs={refs.Values.Sum()} blobs={refs.Count} shared={count - edits}");
    store.Remove(first);
    if (store.CollectGarbage() != edits) throw new InvalidDataException();
    Measure("restoreShared", () => store.Materialize(second, dst, opts));
    if (store.OpenTree(second).Manifest.CompareDirectory(dst).Count != 0) throw new InvalidDataException();
    store.Remove(second);
    if (store.CollectGarbage() != count) throw new InvalidDataException();
    ReFS.DeleteDirectory(dst);
    if (bytes < ReFS.Probe(src).ClusterBytes) return;
    for (int i = 0; i < count; i++) File.WriteAllBytes(FileAt(src, i), expected);
    string hot = store.Import(src);
    CloneReport result = default;
    Measure("hot", () => result = store.Materialize(hot, dst, opts), () => result);
    Console.Error.WriteLine($"hot files={result.Files} rotations={result.Rotations} rotationBytes={result.RotationBytes} fallbacks={result.ReferenceLimitFallbacks}");
    if (result.Files != count || result.Rotations != (count - 1) / 8000 || result.ReferenceLimitFallbacks != 0 || store.Verify(hot) != 1) throw new InvalidDataException();
    for (int i = 0; i < count; i++) if (!File.ReadAllBytes(FileAt(dst, i)).AsSpan().SequenceEqual(expected)) throw new InvalidDataException();
    ReFS.DeleteDirectory(dst);
}
#endif

void Fanout()
{
    for (round = 1; round <= rounds; round++)
    {
        string[] targets = Enumerable.Range(0, 8).Select(i => dst + i).ToArray();
        Measure("eight", () => Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 8 }, t => ReFS.CloneDirectory(src, t, opts)));
        foreach (string t in targets) { Read(t, 0, 100); ReFS.DeleteDirectory(t); }
    }
}
void Layer()
{
    string project = $"bench/p{count}";
    Measure("import", () => Cli("project", "init", project, src));
    for (round = 1; round <= rounds; round++)
    {
        string branch = $"b{count}r{round}", ws = "host:" + branch;
        Directory.CreateDirectory(dst);
        Measure("fork", () => Cli("branch", "fork", project, branch));
        Measure("mount", () => Cli("workspace", "mount", project, branch, "--host", "--path", dst));
        try
        {
            Measure("read100", () => Read(dst, 0, 100));
            if (round == 1) Measure("readRest", () => Read(dst, 100, count));
            Measure("write1", () => Edit(1, 1));
            Measure("changes", () => Cli("workspace", "changes", ws));
            Measure("commit1", () => Cli("workspace", "commit", ws, "-m", "one"));
            Measure("write100", () => Edit(100, 2));
            Measure("commit100", () => Cli("workspace", "commit", ws, "-m", "batch"));
            using var f = File.OpenRead(FileAt(dst, 0));
            if (f.ReadByte() != 2) throw new InvalidDataException();
        }
        finally { Measure("unmount", () => Cli("workspace", "unmount", ws, "--discard")); }
        Measure("subtree", () => Cli("project", "export", project, alt, "--path", "/d00000"));
        ReadSubtree(Directory.Exists(Path.Combine(alt, "d00000")) ? Path.Combine(alt, "d00000") : alt);
        Directory.Delete(alt, true);
        if (round == 1)
        {
            Measure("export", () => Cli("project", "export", project, alt));
            Measure("nativeRead", () => Read(alt, 0, count));
            Directory.Delete(alt, true);
        }
    }
}
void LayerFeatures()
{
    string project = $"bench/features{count}";
    const string name = "/d00000/f000000";
    File.WriteAllText(FileAt(src, 0), "baseline text\n");
    Measure("import", () => Cli("project", "init", project, src));
    Cli("branch", "fork", project, "work");
    string data = Path.Combine(root, "replacement");
    File.WriteAllText(data, "edited text\n");
    string answer = "";
    for (round = 1; round <= rounds; round++)
    {
        Measure("directText", () => answer = Cli("file", "read", project, "work", name, "--json"));
        if (!answer.Contains("baseline text")) throw new InvalidDataException(answer);
    }
    round = 1;
    Measure("directWrite", () => Cli("file", "write", project, "work", name, "--from", data, "-m", "edit"));
    if (!Cli("file", "read", project, "work", name).Contains("edited text") ||
        !Cli("file", "read", project, "main", name).Contains("baseline text")) throw new InvalidDataException("Branch isolation failed");
    Measure("diff", () => answer = Cli("commit", "diff", project, "work", "--from", "main", "--json"));
    if (!answer.Contains("f000000")) throw new InvalidDataException(answer);
    Console.Error.WriteLine(answer);
    Measure("stats", () => answer = Cli("project", "stats", project, "--json"));
    Console.Error.WriteLine(answer);
    using var stats = JsonDocument.Parse(answer);
    if (stats.RootElement.TryGetProperty("partial", out var partial) && partial.GetBoolean())
    {
        Measure("statsSubtree", () => answer = Cli("project", "stats", project, "--path", "/d00000", "--json"));
        using var subset = JsonDocument.Parse(answer);
        if (subset.RootElement.GetProperty("file_count").GetInt32() != Math.Min(width, count)) throw new InvalidDataException(answer);
        Console.Error.WriteLine(answer);
    }
    else if (stats.RootElement.GetProperty("file_count").GetInt32() != count) throw new InvalidDataException(answer);
    Measure("verify", () => answer = Cli("project", "verify", project, "--json"));
    Console.Error.WriteLine(answer);
    using var verification = JsonDocument.Parse(answer);
    if (verification.RootElement.GetProperty("problems_count").GetInt32() != 0) throw new InvalidDataException(answer);
    string[] names = Enumerable.Range(0, 8).Select(i => "multi" + i).ToArray();
    var mounted = new System.Collections.Concurrent.ConcurrentBag<string>();
    try
    {
        Measure("eight", () => Parallel.ForEach(names, new ParallelOptions { MaxDegreeOfParallelism = 8 }, branch =>
        {
            string path = Directory.CreateDirectory(Path.Combine(root, branch)).FullName;
            Cli("branch", "fork", project, branch);
            Cli("workspace", "mount", project, branch, "--host", "--path", path);
            mounted.Add(branch);
        }));
        foreach (string branch in names) File.WriteAllText(FileAt(Path.Combine(root, branch), 0), branch);
        foreach (string branch in names)
            if (File.ReadAllText(FileAt(Path.Combine(root, branch), 0)) != branch) throw new InvalidDataException(branch);
    }
    finally
    {
        foreach (string branch in mounted) Cli("workspace", "unmount", "host:" + branch, "--discard");
    }
}

string Cli(params string[] arguments)
{
    var start = new ProcessStartInfo(Path.GetFullPath(args[7])) { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root };
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    start.Environment.Remove("LAYERFS_BUILD");
    start.Environment["LAYERFS_ROOT"] = Path.Combine(root, "data");
    start.Environment["LAYERFS_CALLER"] = "fufubench";
    start.Environment["LAYERFS_TEST_HOST_IDLE_MS"] = "15000";
    using var proc = Process.Start(start)!;
    string output = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0) throw new IOException($"layerfs {string.Join(' ', arguments)} failed ({proc.ExitCode}) {output}");
    return output;
}
