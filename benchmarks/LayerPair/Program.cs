using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

string? configuredBash = Environment.GetEnvironmentVariable("PAIR_BASH");
string bash = string.IsNullOrWhiteSpace(configuredBash) ? @"C:\Program Files\Git\bin\bash.exe" : configuredBash;
if (args is ["shell", var cwd])
{
    // Independent control. Never subtract this from a measured command or warm up a paired run implicitly.
    if (!Path.IsPathFullyQualified(bash) || !File.Exists(bash)) throw new FileNotFoundException(bash);
    Console.WriteLine(JsonSerializer.Serialize(new { shell_ms = RunShell(bash, Path.GetFullPath(cwd), ":", 15) }));
    return 0;
}
static bool Flag(string name, bool fallback = false) => Environment.GetEnvironmentVariable(name) switch
{
    null or "" => fallback, "0" => false, "1" => true, _ => throw new ArgumentException($"{name} must be 0 or 1")
};
bool probeReads = Flag("PAIR_FR1_PROBE");
var options = new StoreOptions { CollectTimings = Flag("PAIR_TIMINGS") || probeReads };
if (!Flag("PAIR_READ_CACHE", true)) options = options with { ReadIndexCacheEntries = 0 };
if (args is ["fr1-reopen", var db])
{
    Fr1Probe.Reopen(db, options);
    return 0;
}
if (args is not [var action, var parentArg, var inputArg, var selector])
    throw new ArgumentException("LayerPair init <ReFS-parent> <inputs> <name> | workspace <ReFS-parent> <inputs> <plan.json> | shell <cwd>");
string parent = Path.GetFullPath(parentArg), inputs = Path.GetFullPath(inputArg);
var volume = ReFS.Probe(parent);
if (!Directory.Exists(parent) || !Directory.Exists(inputs) || !volume.SupportsBlockCloning ||
    volume.FileSystem != "ReFS" || volume.VolumeId != ReFS.Probe(inputs).VolumeId)
    throw new ArgumentException("Both directories must be on the same ReFS volume.");
Console.Error.WriteLine($"{Environment.OSVersion}, .NET {Environment.Version}, {Environment.ProcessorCount} CPUs, {volume.FileSystem} cluster={volume.ClusterBytes}, dev={volume.IsDevDrive}");
var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
if (action == "init")
{
    // Same directory, contents and stable timestamps as the Rust example. Start each group in a new process.
    var expected = selector switch
    {
        "tiny1k" => "effd7c1a91afbbb9b85f2e67d8a3e9303ac746a954ab25f83468db108aa6c2c6",
        "block1k" => "c7b7fcd1aa5a41d67feeb43dcb7a930d47f622ab8a1e7d88e0e770f927b005c4",
        "tiny10k" => "935241d565945ddd42c82bca7bb3c5171a83e115ac7eac05a23d9dc8da9fb1d4",
        _ => throw new ArgumentException("Unexpected import group")
    };
    string path = Path.Combine(parent, "init-" + Guid.NewGuid().ToString("N"));
    string source = Path.Combine(inputs, selector);
    long t0 = Stopwatch.GetTimestamp();
    var store = SnapshotStore.Open(path, options);
    long t1 = Stopwatch.GetTimestamp();
    var id = store.Initialize("main", source);
    long t2 = Stopwatch.GetTimestamp();
    var phases = options.CollectTimings ? new PhaseLog() : null;
    phases?.Collect(store, "init");
    var reopened = SnapshotStore.Open(path);
    var manifest = reopened.Manifest(reopened.Head("main"));
    var digest = Digest(reopened, id, payload: true, includeDirectories: false);
    if (reopened.Head("main") != id || digest != expected) throw new InvalidDataException("Import changed bytes");
    Console.WriteLine(JsonSerializer.Serialize(new { group = selector, bootstrap_ms = Ms(t0, t1), init_ms = Ms(t1, t2),
        operation_ms = Ms(t0, t2), files = manifest.FileCount, entries = manifest.Entries.Count, bytes = manifest.LogicalBytes,
        digest, verified = true, phases }, json));
    ReFS.DeleteDirectory(path);
    return 0;
}
if (action != "workspace") throw new ArgumentException(action);
var plan = File.ReadAllBytes(selector);
// Only run the fixed, reviewed batch of shell commands. Data files cannot supply arbitrary commands.
if (Hex(SHA256.HashData(plan)) != "78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69")
    throw new InvalidDataException("Workload plan differs from the reviewed suite");
var jobs = JsonSerializer.Deserialize<Workload[]>(plan, json)!;
if (Environment.GetEnvironmentVariable("PAIR_CASES") is { Length: > 0 } selected)
{
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PAIR_COMPLETED")))
        throw new ArgumentException("Use PAIR_CASES for a diagnostic subset or PAIR_COMPLETED for full-run recovery, not both");
    var names = selected.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
    if (!names.IsSubsetOf(jobs.Select(job => job.Case))) throw new ArgumentException("Unknown PAIR_CASES selection");
    jobs = jobs.Where(job => names.Contains(job.Case)).ToArray();
}
// After a process interruption the caller may supply the already completed, verified prefix.
if (Environment.GetEnvironmentVariable("PAIR_COMPLETED") is { Length: > 0 } prefix)
{
    int skip = 0;
    foreach (var line in File.ReadLines(prefix))
    {
        var done = JsonSerializer.Deserialize<Result>(line, json)!;
        if (skip >= jobs.Length) throw new InvalidDataException("Completed rows exceed the plan");
        var wanted = jobs[skip++];
        if (!done.ok || !done.verified || done.Case != wanted.Case || done.Size != wanted.Size ||
            done.before != wanted.Before || done.after != wanted.After)
            throw new InvalidDataException("Completed rows do not match the plan");
    }
    jobs = jobs[skip..];
}
if (!Path.IsPathFullyQualified(bash) || !File.Exists(bash)) throw new FileNotFoundException(bash);
bool passed = true;
foreach (var job in jobs)
{
    string root = Directory.CreateDirectory(Path.Combine(parent, "row-" + Guid.NewGuid().ToString("N"))).FullName;
    var output = new Result(job.Case, job.Size) { phases = options.CollectTimings ? new PhaseLog() : null };
    try
    {
        string basePath = Path.Combine(root, "db"), tree = Path.Combine(inputs, job.Input);
        var start = Stopwatch.GetTimestamp();
        var store = SnapshotStore.Open(basePath, options);
        var seed = store.Initialize("main", tree);
        store.CreateBranch("lane", seed);
        output.prep_ms = Since(start);
        output.phases?.Collect(store, "prep");
        GenerationId head = seed;
        if (job.Case == "FR1")
        {
            start = Stopwatch.GetTimestamp();
            var bytes = Fr1Probe.Read(store);
            output.call_ms = Since(start);
            output.phases?.Collect(store, "read");
            if (!bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(tree, "d000/f001.py"))))
                throw new InvalidDataException("Direct file mismatch");
            output.file_sha256 = Hex(SHA256.HashData(bytes));
            if (probeReads) output.fr1 = Fr1Probe.Run(store, output.file_sha256);
        }
        else
        {
            string work = Path.Combine(root, "work");
            start = Stopwatch.GetTimestamp();
            using var ws = store.Fork("lane", work);
            output.mount_ms = Since(start);
            output.phases?.Collect(store, "open");
            if (options.CollectTimings)
                output.binding_bytes = new FileInfo(Directory.EnumerateFiles(Path.Combine(basePath, "workspaces"), "*.json").Single()).Length;
            output.exec_ms = output.commit_ms = 0;
            int cycles = job.Case == "W2" ? 20 : 1;
            for (int i = 1; i <= cycles; ++i)
            {
                var command = job.Case == "W2" ? job.Command.Replace("{i}", i.ToString()) : job.Command;
                double exec = RunShell(bash, ws.Root, command, job.Budget);
                start = Stopwatch.GetTimestamp();
                var checkpoint = ws.Checkpoint();
                long split = Stopwatch.GetTimestamp();
                var published = store.Publish(ws, "lane", head);
                long end = Stopwatch.GetTimestamp();
                var commit = Ms(start, end);
                output.phases?.Collect(store, "commit", i);
                if (!published.Published || published.WorkspaceUpdateError != null || published.Head != checkpoint.Id)
                    throw new IOException("Branch publication failed");
                head = published.Head;
                if (i == 1 && options.CollectTimings)
                    output.first_manifest_bytes = new FileInfo(Path.Combine(basePath, "generations", head.Value, "manifest.bin")).Length;
                output.exec_ms += exec;
                output.commit_ms += commit;
                output.cycles.Add(new { cycle = i, exec_ms = exec, commit_ms = commit,
                    checkpoint_ms = Ms(start, split), publish_ms = Ms(split, end), checkpoint.JournalRecords, checkpoint.Incremental,
                    checkpoint.ChangedPaths, checkpoint.HashedFiles, checkpoint.ReusedHashes, checkpoint.ScannedDirectories,
                    checkpoint.FallbackReason });
            }
            start = Stopwatch.GetTimestamp();
            ws.Destroy();
            output.unmount_ms = Since(start);
            if (Directory.Exists(work)) throw new IOException("Workspace survived destroy");
        }
        output.ok = true;
        // Reopen and check committed bytes after closing the workspace. Validation is never timed.
        var reopened = SnapshotStore.Open(basePath);
        if (reopened.Head("main") != seed || reopened.Head("lane") != head)
            throw new InvalidDataException("Head isolation failed");
        output.before = Digest(reopened, seed, payload: false);
        if (job.Case != "FR1") output.after = Digest(reopened, head, payload: true);
        if (output.before != job.Before || (job.Case != "FR1" && output.after != job.After))
            throw new InvalidDataException("Tree digest differs from oracle");
        output.verified = true;
    }
    catch (Exception error)
    {
        passed = false;
        output.reason = error.Message;
        Console.Error.WriteLine($"{job.Case}/{job.Size} preserved {root}: {error}");
    }
    Console.WriteLine(JsonSerializer.Serialize(output, json));
    if (output.verified) ReFS.DeleteDirectory(root);
}
return passed ? 0 : 1;

static double Ms(long a, long b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
static double Since(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

static string Digest(SnapshotStore store, GenerationId id, bool payload, bool includeDirectories = true)
{
    static string Key(TreeEntry entry) => entry.RelativePath.Replace('\\', '/');
    var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    if (payload) store.VisitFiles(id, (entry, file) => hashes.Add(Key(entry), SHA256.HashData(file)));
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var entry in store.Manifest(id).Entries.OrderBy(Key, StringComparer.Ordinal))
    {
        string path = Key(entry);
        bool dir = entry.Kind == EntryKind.Directory;
        if (!dir && entry.Kind != EntryKind.File) throw new InvalidDataException("Unexpected link");
        if (!includeDirectories && dir) continue;
        string prefix = !includeDirectories ? "" : dir ? "D " : "F ";
        hash.AppendData(Encoding.UTF8.GetBytes(prefix + path + "\n"));
        if (dir) continue;
        byte[] expected = Convert.FromHexString(entry.Sha256!);
        if (payload && !hashes[path].AsSpan().SequenceEqual(expected)) throw new InvalidDataException(path);
        hash.AppendData(expected);
    }
    return Hex(hash.GetHashAndReset());
}

static double RunShell(string bash, string cwd, string command, double budget)
{
    var start = new ProcessStartInfo(bash) { WorkingDirectory = cwd, UseShellExecute = false,
        RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    foreach (var key in start.Environment.Keys.Where(k => k is "BASH_ENV" or "ENV" or "CDPATH" || k.StartsWith("BASH_FUNC_", StringComparison.Ordinal)).ToArray())
        start.Environment.Remove(key);
    start.Environment["MSYS2_ARG_CONV_EXCL"] = "*";
    start.ArgumentList.Add("--noprofile");
    start.ArgumentList.Add("--norc");
    start.ArgumentList.Add("-c");
    // Keep the upstream script intact and select installed Python instead of the Windows Store shim.
    start.ArgumentList.Add("export PATH=/usr/bin:$PATH; python3() { python.exe \"$@\"; }; " + command);
    long t = Stopwatch.GetTimestamp();
    using var proc = Process.Start(start)!;
    var stdout = proc.StandardOutput.ReadToEndAsync();
    var stderr = proc.StandardError.ReadToEndAsync();
    if (!proc.WaitForExit(checked((int)(budget * 1000))))
    {
        proc.Kill(entireProcessTree: true);
        proc.WaitForExit();
        throw new TimeoutException("Bash workload exceeded its budget");
    }
    Task.WaitAll(stdout, stderr);
    var elapsed = Since(t);
    if (proc.ExitCode != 0) throw new IOException($"Bash exited {proc.ExitCode}: {stderr.Result}");
    return elapsed;
}

record Workload(string Suite, string Case, string Size, string Input, string Command, double Budget, string Before, string After);
sealed record Result(string Case, string Size)
{
    public bool ok { get; set; }
    public bool verified { get; set; }
    public string? reason { get; set; }
    public double prep_ms { get; set; }
    public double? mount_ms { get; set; }
    public double? exec_ms { get; set; }
    public double? commit_ms { get; set; }
    public double? unmount_ms { get; set; }
    public double? call_ms { get; set; }
    public long? binding_bytes { get; set; }
    public long? first_manifest_bytes { get; set; }
    public string? before { get; set; }
    public string? after { get; set; }
    public string? file_sha256 { get; set; }
    public List<object> cycles { get; } = [];
    public PhaseLog? phases { get; init; }
    public Fr1Probe.Report? fr1 { get; set; }
}

// Drain after the outer stopwatch stops. No user callback or JSON encoding runs inside a Store lock.
sealed class PhaseLog : List<object>
{
    public void Collect(SnapshotStore store, string operation, int? cycle = null)
    {
        foreach (var t in store.TakeTimings())
            Add(new { operation, cycle, phase = t.Phase.ToString(), calls = t.Calls,
                wall_ms = t.WallTime.TotalMilliseconds, parallel_worker_ms = t.ParallelWorkerTime.TotalMilliseconds,
                hash_ms = t.HashTime.TotalMilliseconds, copy_ms = t.CopyTime.TotalMilliseconds,
                hashed_bytes = t.HashedBytes, cloned_bytes = t.ClonedBytes, copied_bytes = t.CopiedBytes,
                reference_limit_fallbacks = t.ReferenceLimitFallbacks, journal_records = t.JournalRecords,
                fallback_count = t.FallbackCount, fallback_reason = t.LastFallbackReason });
    }
}
