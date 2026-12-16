using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

string? configuredBash = Environment.GetEnvironmentVariable("PAIR_BASH");
string bash = ResolveBash(configuredBash, Environment.GetEnvironmentVariable("PAIR_BASH_ENTRY"));
if (args is ["shell-cost", var folder, var count])
{
    string pwsh = PowerShellWorkloads.Executable();
    int repeats = int.Parse(count, CultureInfo.InvariantCulture);
    if (repeats is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(count));
    for (int r = 0; r < repeats; r++)
    foreach (bool external in new[] { false, true })
    for (int j = 0; j < 2; j++)
    {
        bool ps = (r + j) % 2 == 0;
        string command = external ? "python.exe -I -S -c 'print(7301)'" : ps ? "$null" : ":";
        var run = RunShell(ps ? pwsh : bash, Path.GetFullPath(folder), command, 20, ps);
        if (run.Stdout.Trim() != (external ? "7301" : "") || run.Stderr.Length != 0)
            throw new InvalidDataException("Unexpected shell output");
        Console.WriteLine(JsonSerializer.Serialize(new { r, shell = ps ? "pwsh" : "bash", external, ms = run.ElapsedMs, verified = true }));
    }
    return 0;
}
if (args is ["shell", var cwd])
{
    // Independent control. Never subtract this from a measured command or warm up a paired run implicitly.
    if (!Path.IsPathFullyQualified(bash) || !File.Exists(bash)) throw new FileNotFoundException(bash);
    Console.WriteLine(JsonSerializer.Serialize(new { shell_ms = RunShell(bash, Path.GetFullPath(cwd), ":", 15).ElapsedMs }));
    return 0;
}
if (args is ["shell-run", var probeCwd, var budgetArg, var probeCommand])
{
    // Diagnostic entry for semantic comparison and cleanup checks. Not used by the measured benchmark plan.
    if (!Path.IsPathFullyQualified(bash) || !File.Exists(bash)) throw new FileNotFoundException(bash);
    if (!double.TryParse(budgetArg, NumberStyles.Float, CultureInfo.InvariantCulture, out double budget) ||
        !(budget > 0 && budget <= 600))
        throw new ArgumentException("shell-run budget must be a positive number of seconds");
    try
    {
        var run = RunShell(bash, Path.GetFullPath(probeCwd), probeCommand, budget);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, bash, shell_ms = run.ElapsedMs, stdout = run.Stdout, stderr = run.Stderr }));
    }
    catch (TimeoutException error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, bash, error = "timeout", message = error.Message }));
    }
    catch (IOException error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, bash, error = "exit", message = error.Message }));
    }
    return 0;
}
static bool Flag(string name, bool fallback = false) => Environment.GetEnvironmentVariable(name) switch
{
    null or "" => fallback, "0" => false, "1" => true, _ => throw new ArgumentException($"{name} must be 0 or 1")
};
bool probeReads = Flag("PAIR_FR1_PROBE");
var options = StoreStress.Configure("PAIR_WORKERS", out int workers) with { CollectTimings = Flag("PAIR_TIMINGS") || probeReads };
bool warm = Flag("PAIR_WARM");
if (warm && workers == 0) throw new ArgumentException("PAIR_WARM requires PAIR_WORKERS");
if (!Flag("PAIR_READ_CACHE", true)) options = options with { ReadIndexCacheEntries = 0 };
if (Environment.GetEnvironmentVariable("PAIR_READ_AHEAD_BYTES") is { Length: > 0 } setting)
{
    if (!long.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out long budgetBytes))
        throw new ArgumentException("PAIR_READ_AHEAD_BYTES must be a nonnegative integer");
    options = options with { ForkReadAheadBytes = budgetBytes };
}
if (args is ["fr1-reopen", var db])
{
    Fr1Probe.Reopen(db, options);
    return 0;
}
if (args is not [var action, var parentArg, var inputArg, var selector])
    throw new ArgumentException("LayerPair init <ReFS-parent> <inputs> <name> | workspace <ReFS-parent> <inputs> <plan.json> | shell <cwd> | shell-run <cwd> <budget-seconds> <command>");
string parent = Path.GetFullPath(parentArg), inputs = Path.GetFullPath(inputArg);
var volume = ReFS.Probe(parent);
if (!Directory.Exists(parent) || !Directory.Exists(inputs) || !volume.SupportsBlockCloning ||
    volume.FileSystem != "ReFS" || volume.VolumeId != ReFS.Probe(inputs).VolumeId)
    throw new ArgumentException("Both directories must be on the same ReFS volume.");
Console.Error.WriteLine($"{Environment.OSVersion}, .NET {Environment.Version}, {Environment.ProcessorCount} CPUs, {volume.FileSystem} cluster={volume.ClusterBytes}, dev={volume.IsDevDrive}");
var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
if (action is "init" or "init-extra")
{
    // Same directory, contents and stable timestamps as the Rust example. Start each group in a new process.
    if (action == "init-extra" && (Path.GetFileName(selector) != selector || selector.Length == 0 ||
        selector.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))) throw new ArgumentException("Invalid group name");
    var expected = action == "init-extra" ? Environment.GetEnvironmentVariable("PAIR_INPUT_SHA256") ??
        throw new ArgumentException("Supply PAIR_INPUT_SHA256 from the namespace verifier") : selector switch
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
        digest, verified = true, phases, workers, pool_threads = ThreadPool.ThreadCount }, json));
    ReFS.DeleteDirectory(path);
    return 0;
}
bool session = action is "loop-pwsh" or "loop-bash";
bool powershell = action is "workspace-pwsh" or "loop-pwsh";
if (session && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PAIR_COMPLETED")))
    throw new ArgumentException("A diagnostic session cannot resume the official suite");
if (powershell)
{
    bash = PowerShellWorkloads.Executable();
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PAIR_COMPLETED")))
        throw new ArgumentException("A diagnostic shell run cannot resume the official suite");
}
else if (action is not ("workspace" or "workspace-extra") && !session) throw new ArgumentException(action);
var plan = File.ReadAllBytes(selector);
// Only run the fixed, reviewed batch of shell commands. Data files cannot supply arbitrary commands.
string planDigest = action == "workspace-extra" ? "1eabddb882e2cddf8945455ec49c121b16df7218cdbe6bbb4ad202759b15c27f"
    : "78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69";
if (Hex(SHA256.HashData(plan)) != planDigest)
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
if (powershell)
{
    jobs = jobs.Where(job => PowerShellWorkloads.Supports(job.Case)).ToArray();
    if (jobs.Length == 0) throw new ArgumentException("No translated PowerShell cases selected");
}
if (session) jobs = [jobs.Single(job => job.Case == "W2")];
// After a process interruption the caller may supply the already completed, verified prefix.
if (Environment.GetEnvironmentVariable("PAIR_COMPLETED") is { Length: > 0 } prefix)
{
    int skip = 0;
    foreach (var line in File.ReadLines(prefix))
    {
        var done = JsonSerializer.Deserialize<Result>(line, json)!;
        if (skip >= jobs.Length) throw new InvalidDataException("Completed rows exceed the plan");
        var wanted = jobs[skip++];
        if (!done.ok || !done.verified || done.read_ahead_budget != options.ForkReadAheadBytes ||
            done.workers != workers || done.warm != warm ||
            done.Case != wanted.Case || done.Size != wanted.Size ||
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
    var output = new Result(job.Case, job.Size) { phases = options.CollectTimings ? new PhaseLog() : null,
        read_ahead_budget = options.ForkReadAheadBytes, workers = workers, warm = warm };
    try
    {
        string basePath = Path.Combine(root, "db"), tree = Path.Combine(inputs, job.Input);
        var start = Stopwatch.GetTimestamp();
        var store = SnapshotStore.Open(basePath, options);
        var seed = store.Initialize("main", tree);
        store.CreateBranch("lane", seed);
        using var pool = warm && job.Case != "FR1" ? store.EnableWorkspaceReuse("lane") : null;
        if (pool != null)
        {
            long prime = Stopwatch.GetTimestamp();
            var built = pool.WarmAsync(1).AsTask().GetAwaiter().GetResult();
            output.prime_ms = Since(prime);
            if (built.Ready < 1) throw new IOException("No workspace ready after warmup");
        }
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
            if (pool != null) output.adopted = pool.Snapshot().Adopted;
            output.phases?.Collect(store, "open");
            if (options.CollectTimings)
                output.binding_bytes = new FileInfo(Directory.EnumerateFiles(Path.Combine(basePath, "workspaces"), "*.json").Single()).Length;
            output.exec_ms = output.commit_ms = 0;
            int cycles = job.Case == "W2" ? 20 : 1;
            long cyclesStart = Stopwatch.GetTimestamp();
            using var loop = session ? new CycleShell(bash, ws.Root, powershell) : null;
            for (int i = 1; i <= cycles; ++i)
            {
                var command = job.Case == "W2" ? job.Command.Replace("{i}", i.ToString()) : job.Command;
                double remaining = cycles == 1 ? job.Budget : job.Budget - Stopwatch.GetElapsedTime(cyclesStart).TotalSeconds;
                if (remaining <= 0) throw new TimeoutException("Workspace cycle budget expired");
                if (powershell) command = PowerShellWorkloads.Translate(job, i);
                var shell = loop == null ? RunShell(bash, ws.Root, command, remaining, powershell)
                    : loop.Append(i, cycles, cyclesStart, job.Budget);
                double exec = shell.ElapsedMs;
                // A pipeline may report success even if find or du failed. The final tree alone cannot prove a read.
                if (job.Case is "T1" or "T2" or "T3" && !string.IsNullOrWhiteSpace(shell.Stderr))
                    throw new InvalidDataException("Read workload emitted errors: " + shell.Stderr);
                if (job.Case == "T3" && shell.Stdout.TrimEnd().Split('\n')[^1].Trim() != (job.Size == "1k" ? "1011" : "10101"))
                    throw new InvalidDataException("Wrong entry count from find | wc");
                start = Stopwatch.GetTimestamp();
                var checkpoint = ws.Checkpoint();
                long split = Stopwatch.GetTimestamp();
                var published = store.Publish(ws, "lane", head);
                long end = Stopwatch.GetTimestamp();
                if (cycles > 1 && Stopwatch.GetElapsedTime(cyclesStart, end).TotalSeconds > job.Budget)
                    throw new TimeoutException("Workspace cycle budget expired");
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
            output.release_ms = Since(start);
            pool?.Dispose(); // Include pool teardown in the total even when the workspace was recycled.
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
    // Diagnostic results have their own envelope. They cannot enter the official pairing by accident.
    output.pool_threads = ThreadPool.ThreadCount;
    Console.WriteLine(powershell || session ? JsonSerializer.Serialize(new { shell = powershell ? "pwsh" : "bash", session, result = output }, json)
        : JsonSerializer.Serialize(output, json));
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

static string ResolveBash(string? configuredBash, string? configuredEntry)
{
    if (!string.IsNullOrWhiteSpace(configuredBash))
    {
        if (!string.IsNullOrWhiteSpace(configuredEntry))
            throw new ArgumentException("Use PAIR_BASH or PAIR_BASH_ENTRY, not both");
        return configuredBash;
    }
    string root = Environment.GetEnvironmentVariable("PAIR_GIT_ROOT") is { Length: > 0 } configuredRoot
        ? configuredRoot : @"C:\Program Files\Git";
    return configuredEntry?.Trim().ToLowerInvariant() switch
    {
        null or "" or "bin" => Path.Combine(root, "bin", "bash.exe"),
        "usr" or "usr/bin" or @"usr\bin" => Path.Combine(root, "usr", "bin", "bash.exe"),
        _ => throw new ArgumentException("PAIR_BASH_ENTRY must be bin or usr")
    };
}

// Mirror the bin/bash.exe launcher when usr/bin/bash.exe is selected by entry or by explicit path.
static void ApplyFastGitBashEnvironment(ProcessStartInfo start)
{
    if (!OperatingSystem.IsWindows()) return;
    string full = Path.GetFullPath(start.FileName);
    if (!full.EndsWith(@"\usr\bin\bash.exe", StringComparison.OrdinalIgnoreCase)) return;
    string? root = Directory.GetParent(full)?.Parent?.Parent?.FullName;
    if (root is null || !File.Exists(Path.Combine(root, @"bin\bash.exe"))) return;
    string prefix = File.Exists(Path.Combine(root, @"ucrt64\bin\git.exe")) ? "ucrt64" :
        File.Exists(Path.Combine(root, @"mingw64\bin\git.exe")) ? "mingw64" :
        throw new InvalidOperationException($"Cannot infer the Git Bash environment under {root}");

    // ProcessStartInfo's Windows environment already compares keys case-insensitively.
    var env = start.Environment;
    string? Get(string key) => env.TryGetValue(key, out var value) ? value : null;
    if (!env.TryGetValue("HOME", out var home))
    {
        string? profile = Get("HOMEPATH") is { } path ? Get("HOMEDRIVE") + path : null;
        home = !string.Equals(profile, Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(profile) ? profile : Get("USERPROFILE");
        if (home is not null) env["HOME"] = home;
    }
    // The launcher appends a Windows separator even for a POSIX HOME ending in '/'.
    string homeBin = (home ?? "").TrimEnd('\\') + @"\bin";
    env["PATH"] = string.Join(';', Path.Combine(root, prefix, "bin"), Path.GetDirectoryName(full), homeBin, Get("PATH"));
    env["MSYSTEM"] = prefix.ToUpperInvariant();
    env["EXEPATH"] = Path.Combine(root, "bin");
    env.TryAdd("PLINK_PROTOCOL", "ssh");
}

static int RemainingMs(long start, double budget)
{
    double remaining = budget * 1000 - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    return remaining <= 0 ? 0 : remaining >= int.MaxValue ? int.MaxValue : (int)Math.Ceiling(remaining);
}

static void StopShellProcess(Process proc, ProcessJob? job, Task[] drains)
{
    // Bound cleanup even when the job could not be attached or a pipe holder escaped the tree.
    long cleanup = Stopwatch.GetTimestamp();
    if (job?.Terminate() != true && !proc.HasExited)
    {
        try { proc.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (proc.HasExited) { }
    }
    proc.WaitForExit(RemainingMs(cleanup, 5));
    try { Task.WaitAll(drains, RemainingMs(cleanup, 5)); }
    catch (AggregateException) { } // Preserve the original timeout.
}

static ShellRun RunShell(string bash, string cwd, string command, double budget, bool powershell = false)
{
    var start = new ProcessStartInfo(bash) { WorkingDirectory = cwd, UseShellExecute = false,
        // Use the existing host console when available. Keep both pipes, a fresh process and a fresh Job.
        RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = !ProcessJob.CanShareConsole,
        StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false) };
    var env = start.Environment;
    foreach (var key in new[] { "PAIR_BASH", "PAIR_BASH_ENTRY", "PAIR_GIT_ROOT", "PAIR_WORKERS", "PAIR_WARM", "PAIR_READ_AHEAD_BYTES", "BASH_ENV", "ENV", "CDPATH",
        "SHELLOPTS", "BASHOPTS", "MSYS2_ARG_CONV_EXCL" })
        env.Remove(key);
    foreach (var key in env.Keys.Where(k => k.StartsWith("BASH_FUNC_", StringComparison.OrdinalIgnoreCase)).ToArray())
        env.Remove(key);
    if (powershell)
    {
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command" }) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; $PSNativeCommandUseErrorActionPreference=$true; " + command);
    }
    else
    {
        env["MSYS2_ARG_CONV_EXCL"] = "*";
        ApplyFastGitBashEnvironment(start);
        start.ArgumentList.Add("--noprofile");
        start.ArgumentList.Add("--norc");
        start.ArgumentList.Add("-c");
        // Keep the upstream script intact and select installed Python instead of the Windows Store shim.
        start.ArgumentList.Add("export PATH=/usr/bin:$PATH; python3() { python.exe \"$@\"; }; " + command);
    }
    long t = Stopwatch.GetTimestamp();
    using var proc = Process.Start(start)!;
    using var job = ProcessJob.TryAttach(proc);
    var stdout = proc.StandardOutput.ReadToEndAsync();
    var stderr = proc.StandardError.ReadToEndAsync();
    Task[] drains = [stdout, stderr];
    bool exited = proc.WaitForExit(RemainingMs(t, budget));
    // After a shell failure, stop any surviving pipe holders and drain the buffered error.
    if (exited && proc.ExitCode != 0) job?.Terminate();
    // Successful commands can still have descendants writing to either pipe. Share the original deadline.
    if (!exited || !Task.WaitAll(drains, RemainingMs(t, budget)))
    {
        StopShellProcess(proc, job, drains);
        throw new TimeoutException(powershell ? "PowerShell workload exceeded its budget" : "Bash workload exceeded its budget");
    }
    var elapsed = Since(t);
    if (proc.ExitCode != 0) throw new IOException($"{(powershell ? "PowerShell" : "Bash")} exited {proc.ExitCode}: {stderr.Result}");
    job?.Terminate();
    return new ShellRun(elapsed, stdout.Result, stderr.Result);
}

sealed record ShellRun(double ElapsedMs, string Stdout, string Stderr);

record Workload(string Suite, string Case, string Size, string Input, string Command, double Budget, string Before, string After);
sealed record Result(string Case, string Size)
{
    public bool ok { get; set; }
    public bool verified { get; set; }
    public string? reason { get; set; }
    public int workers { get; set; }
    public int pool_threads { get; set; }
    public bool warm { get; set; }
    public double prime_ms { get; set; }
    public long adopted { get; set; }
    public double release_ms { get; set; }
    public double prep_ms { get; set; }
    public double? mount_ms { get; set; }
    public double? exec_ms { get; set; }
    public double? commit_ms { get; set; }
    public double? unmount_ms { get; set; }
    public double? call_ms { get; set; }
    public long read_ahead_budget { get; set; }
    public long? binding_bytes { get; set; }
    public long? first_manifest_bytes { get; set; }
    public string? before { get; set; }
    public string? after { get; set; }
    public string? file_sha256 { get; set; }
    public List<object> cycles { get; } = [];
    public PhaseLog? phases { get; init; }
    public Fr1Probe.Report? fr1 { get; set; }
}

// A job object makes cleanup of grandchildren independent of their momentary parent and kills pipe holders on close.
sealed class ProcessJob : IDisposable
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern uint GetConsoleCP();
    internal static bool CanShareConsole => OperatingSystem.IsWindows() && GetConsoleCP() != 0;

    const uint ExtendedLimitInformationClass = 9;
    const uint KillOnJobClose = 0x2000;
    IntPtr handle;

    ProcessJob(IntPtr handle) => this.handle = handle;

    public static ProcessJob? TryAttach(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return null;
        var limits = new JobObjectExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
        if (!SetInformationJobObject(handle, ExtendedLimitInformationClass, ref limits,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            CloseHandle(handle);
            return null;
        }
        try
        {
            if (!AssignProcessToJobObject(handle, process.Handle))
            {
                CloseHandle(handle);
                return null;
            }
        }
        catch (InvalidOperationException) { CloseHandle(handle); return null; }
        catch (Win32Exception) { CloseHandle(handle); return null; }
        return new ProcessJob(handle);
    }

    public bool Terminate() => handle != IntPtr.Zero && TerminateJobObject(handle, 1);

    public void Dispose()
    {
        IntPtr h = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (h != IntPtr.Zero) CloseHandle(h);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, uint infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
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
                read_ahead_bytes = t.ReadAheadBytes,
                reference_limit_fallbacks = t.ReferenceLimitFallbacks, journal_records = t.JournalRecords,
                fallback_count = t.FallbackCount, fallback_reason = t.LastFallbackReason });
    }
}
