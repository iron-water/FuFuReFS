using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using FuFuReFS;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length < 6) throw new ArgumentException("Final <refs|layer> parent files bytes rounds width [CLI] [routes] [drive]");
string mode = args[0], parent = Path.GetFullPath(args[1]);
int count = int.Parse(args[2]), bytes = int.Parse(args[3]), rounds = int.Parse(args[4]), width = int.Parse(args[5]);
if (count < 100 || bytes < 8 || rounds < 1 || width < 1 || !Directory.Exists(parent)) throw new ArgumentException();
var sourceTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var parallel = new ParallelOptions { MaxDegreeOfParallelism = 8 };
var keys = Enumerable.Range(0, count).Select(i => Path.Combine($"d{i / width:D5}", $"f{i:D6}")).ToArray();
var edits = Enumerable.Range(0, 100).Select(i => (int)((long)i * count / 100)).ToArray();
// Generate all expected bytes before touching the timed tree. Every file gets independent pseudo-random content.
var random = new Random(568914);
var expected = new byte[count][];
using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
for (int i = 0; i < count; i++)
{
    var data = expected[i] = new byte[bytes];
    random.NextBytes(data);
    BitConverter.TryWriteBytes(data, (long)i);
    digest.AppendData(data);
}
string hash = Convert.ToHexString(digest.GetHashAndReset());
string route = mode, root = "", src = "", work = "";
int round = 0;
const string project = "bench/app";
var opts = new CloneOptions { SmallFileBytes = int.Parse(Environment.GetEnvironmentVariable("FF_THRESHOLD") ?? "0") };
bool reuseOnly = Environment.GetEnvironmentVariable("FF_REUSE") == "1";
Console.Error.WriteLine($"{mode} {Environment.OSVersion} .NET {Environment.Version} CPUs={Environment.ProcessorCount} bytes={bytes} files={count} SHA256={hash}");
if (mode == "consumer")
{
    if (!OperatingSystem.IsWindows() || args.Length != 9 || args[6] is not ("drive" or "unc") || args[7] != hash ||
        Path.GetFileName(parent) != "out" || Path.GetFileName(Path.GetDirectoryName(parent)) != "ff-duel-" + Guid.ParseExact(args[8], "N").ToString("N"))
        throw new InvalidDataException("Unexpected Windows consumer parameters");
    route = args[6]; round = rounds;
    ReadWrite(parent);
    if (route == "drive") Time("dispose", () => ReFS.DeleteDirectory(parent));
    return;
}
if (mode == "refs")
{
    if (!OperatingSystem.IsWindows() || !ReFS.Probe(parent).SupportsBlockCloning) throw new NotSupportedException(parent);
}
else if (mode != "layer" || !OperatingSystem.IsLinux() || args.Length != 9 || !File.Exists(args[6])) throw new ArgumentException();
string token = Guid.NewGuid().ToString("N");
root = Path.Combine(parent, "ff-duel-" + token);
string driveRoot = mode == "layer" ? Path.Combine(Path.GetFullPath(args[8]), "ff-duel-" + token) : "";
src = Path.Combine(root, "src"); work = Path.Combine(root, "work");
Console.Error.WriteLine($"Root={root}");
Console.WriteLine("engine,files,bytes,width,round,stage,ms,cloned,copied,records,scanned,incremental,hash");
if (OperatingSystem.IsLinux()) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
else Directory.CreateDirectory(root);
bool finished = false;
try
{
    Time("seed", Seed);
    if (mode == "refs") RunRefs(); else RunLayer();
    finished = true;
}
finally
{
    if (mode == "refs") ReFS.DeleteDirectory(root);
    else if (finished)
    {
        if (args[7].Split(',').Contains("fuse")) Thread.Sleep(TimeSpan.FromSeconds(17));
        Cli("store", "remove", "bench");
        Directory.Delete(root, true);
        if (Directory.Exists(driveRoot)) Directory.Delete(driveRoot);
    }
    else Console.Error.WriteLine($"Check private mounts and outputs at {root} and {driveRoot}");
}

void Time(string stage, Action action, Func<CloneReport>? clone = null, Func<SyncReport>? sync = null)
{
    long start = Stopwatch.GetTimestamp();
    action();
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var c = clone?.Invoke(); var s = sync?.Invoke();
    Console.WriteLine($"{route},{count},{bytes},{width},{round},{stage},{ms:F4},{c?.ClonedBytes ?? s?.ClonedBytes},{c?.CopiedBytes ?? s?.CopiedBytes},{s?.Tracking?.JournalRecords},{s?.DirectoriesScanned},{s?.Tracking?.Incremental},{hash}");
}
void Seed()
{
    Parallel.For(0, (count + width - 1) / width, parallel, d =>
    {
        Directory.CreateDirectory(Path.Combine(src, $"d{d:D5}"));
        for (int i = d * width; i < Math.Min(count, (d + 1) * width); i++)
        {
            var p = Path.Combine(src, keys[i]);
            File.WriteAllBytes(p, expected[i]); File.SetLastWriteTimeUtc(p, sourceTime);
        }
    });
}
void Check(string path, int index, byte[] data)
{
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
    input.ReadExactly(data.AsSpan(0, bytes));
    if (input.Length != bytes || !data.AsSpan(0, bytes).SequenceEqual(expected[index])) throw new InvalidDataException(path);
}
void ReadWrite(string directory)
{
    byte[] scratch = new byte[bytes];
    void Sequential(int begin, int end)
    {
        for (int i = begin; i < end; i++) Check(Path.Combine(directory, keys[i]), i, scratch);
    }
    Time("read100", () => Sequential(0, 100));
    Time("remaining", () => Sequential(100, count));
    Time("parallelReread", () => Parallel.For(0, count, parallel, () => new byte[bytes], (i, _, buffer) =>
    {
        Check(Path.Combine(directory, keys[i]), i, buffer);
        return buffer;
    }, _ => { }));
    Time("write100", () => Write(directory));
    CheckWrites(directory);
}
void CheckWrites(string directory)
{
    foreach (var i in edits)
    {
        using var file = File.OpenRead(Path.Combine(directory, keys[i]));
        if (file.ReadByte() != (expected[i][0] ^ 0x5a)) throw new InvalidDataException("Missing edit");
    }
}
void Write(string directory)
{
    foreach (var i in edits)
    {
        using var file = File.Open(Path.Combine(directory, keys[i]), FileMode.Open, FileAccess.Write);
        file.WriteByte((byte)(expected[i][0] ^ 0x5a));
    }
}
void VerifyEditsRestored(string directory)
{
    var data = new byte[bytes];
    foreach (var i in edits) Check(Path.Combine(directory, keys[i]), i, data);
}
void CheckSubtree(string directory)
{
    byte[] scratch = new byte[bytes];
    for (int i = 0; i < Math.Min(count, width); i++) Check(Path.Combine(directory, Path.GetFileName(keys[i])), i, scratch);
}
void RunRefs()
{
    for (round = 1; !reuseOnly && round <= rounds; round++)
    {
        CloneReport report = default;
        Time("ready", () => report = ReFS.CloneDirectory(src, work, opts), () => report);
        if (report.Files != count || report.CopiedBytes + report.ClonedBytes != (long)count * bytes ||
            File.GetLastWriteTimeUtc(Path.Combine(work, keys[^1])) != sourceTime) throw new InvalidDataException(report.ToString());
        ReadWrite(work);
        VerifyEditsRestored(src);
        Time("dispose", () => ReFS.DeleteDirectory(work));
        Time("subtree", () => ReFS.CloneDirectory(Path.Combine(src, "d00000"), work, opts));
        CheckSubtree(work);
        ReFS.DeleteDirectory(work);
    }
    // Prepared workspace, accounted separately from first creation.
    var tracked = opts with { Tracker = new() };
    SyncReport result = default; round = 0;
    Time("prepare", () => result = ReFS.SyncDirectory(src, work, tracked), sync: () => result);
    if (result.Files != count || tracked.Tracker.Cursor == null) throw new InvalidDataException(result.ToString());
    for (round = 1; round <= rounds; round++)
    {
        Time("reuseWrite", () => Write(work));
        CheckWrites(work);
        Time("reset", () => result = ReFS.SyncDirectory(src, work, tracked), sync: () => result);
        if (result.Files != 100 || result.Tracking?.Incremental != true) throw new InvalidDataException(result.ToString());
        if (reuseOnly) Time("check100", () => VerifyEditsRestored(work));
        else VerifyEditsRestored(work);
    }
}
void RunLayer()
{
    var routes = args[7].Split(',');
    int first = int.Parse(Environment.GetEnvironmentVariable("FF_FIRST_ROUND") ?? "1");
    if (first < 1) throw new ArgumentOutOfRangeException(nameof(first));
    if (routes.Distinct().Count() != routes.Length || routes.Any(r => r is not ("fuse" or "ext4" or "drive" or "unc"))) throw new ArgumentException();
    if (routes.Contains("drive"))
    {
        if (!Directory.Exists(args[8]) || Directory.Exists(driveRoot)) throw new IOException(driveRoot);
        Directory.CreateDirectory(driveRoot);
    }
    Cli("home", "init"); Cli("store", "create", "bench");
    Time("import", () => Cli("project", "init", project, src));
    if (reuseOnly)
    {
        if (args[7] != "fuse") throw new ArgumentException("Reuse tests require fuse");
        route = "fuse";
        RunFuse();
        VerifyEditsRestored(src);
        return;
    }
    for (round = first; round < first + rounds; round++)
    {
        for (int j = 0; j < routes.Length; j++)
        {
            route = routes[(round - 1 + j) % routes.Length];
            if (route == "fuse") RunFuse();
            else
            {
                string path = Path.Combine(route == "drive" ? driveRoot : root, "out");
                Time("ready", () => Cli("project", "export", project, path));
                if (route == "ext4") ReadWrite(path);
                else WindowsReader(path);
                if (route != "drive") Time("dispose", () => Directory.Delete(path, true));
            }
        }
        route = "layer";
        string subset = Path.Combine(root, "subset");
        Time("subtree", () => Cli("project", "export", project, subset, "--path", "/d00000"));
        CheckSubtree(Directory.Exists(Path.Combine(subset, "d00000")) ? Path.Combine(subset, "d00000") : subset);
        Directory.Delete(subset, true);
    }
    // Confirm that edits to exports and mounted workspaces never modified the imported main tree.
    string verify = Path.Combine(root, "verify");
    Cli("project", "export", project, verify);
    VerifyEditsRestored(verify);
    Directory.Delete(verify, true);
    VerifyEditsRestored(src);
}
void RunFuse()
{
    string branch = "run" + round, ws = "host:" + branch;
    Directory.CreateDirectory(work);
    void Mount() => Cli("workspace", "mount", project, branch, "--host", "--path", work);
    void Unmount() => Cli("workspace", "unmount", ws, "--discard");
    Time(reuseOnly ? "prepare" : "ready", () => { Cli("branch", "fork", project, branch); Mount(); });
    bool mounted = true;
    try
    {
        void Reset() { Unmount(); mounted = false; Mount(); mounted = true; }
        if (reuseOnly)
        {
            for (round = 1; round <= rounds; round++)
            {
                Time("reuseWrite", () => Write(work));
                CheckWrites(work);
                Time("reset", Reset);
                Time("check100", () => VerifyEditsRestored(work));
            }
        }
        else
        {
            ReadWrite(work);
            Time("reset", Reset);
            VerifyEditsRestored(work);
        }
    }
    finally { if (mounted) Time("dispose", Unmount); }
}
void WindowsReader(string directory)
{
    // A detached WSL job loses its Windows process-launch channel. Use the identical reader in a
    // Windows session, with the handoff outside all timers. Only a private GUID and digest cross over.
    if (route == "drive" && Environment.GetEnvironmentVariable("FF_HANDOFF") is { Length: > 0 } exchange)
    {
        string key = Path.Combine(exchange, $"{count}-{bytes}-{round}");
        File.WriteAllLines(key + ".tmp", [token, hash]);
        File.Move(key + ".tmp", key + ".ready");
        var wait = Stopwatch.StartNew();
        while (!File.Exists(key + ".done"))
        {
            if (wait.Elapsed > TimeSpan.FromHours(2)) throw new TimeoutException(key);
            Thread.Sleep(1000);
        }
        if (Directory.Exists(directory)) throw new IOException("Windows reader did not remove the output");
        Console.Write(File.ReadAllText(key + ".done").Replace("\r\n", "\n"));
        return;
    }
    string WinPath(string p) => Run("/usr/bin/wslpath", ["-w", p]).Trim();
    string dll = WinPath(typeof(Program).Assembly.Location);
    string? runtime = Environment.GetEnvironmentVariable("FF_WIN_RUNTIME");
    string[] runtimeArgs = string.IsNullOrEmpty(runtime) ? [] : ["--fx-version", runtime];
    var output = Run("/mnt/c/Program Files/dotnet/dotnet.exe", [.. runtimeArgs, dll, "consumer", WinPath(directory),
        count.ToString(), bytes.ToString(), round.ToString(), width.ToString(), route, hash, token]);
    Console.Write(output.Replace("\r\n", "\n"));
}
void Cli(params string[] words) => Run(args[6], words, true);
string Run(string tool, string[] words, bool layer = false)
{
    var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = root };
    foreach (var word in words) start.ArgumentList.Add(word);
    if (layer)
    {
        start.Environment.Remove("LAYERFS_BUILD");
        start.Environment["LAYERFS_ROOT"] = Path.Combine(root, "data");
        start.Environment["LAYERFS_CALLER"] = "fufubench";
        start.Environment["LAYERFS_TEST_HOST_IDLE_MS"] = "15000";
    }
    using var proc = Process.Start(start)!;
    string text = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0) throw new IOException($"{tool} {string.Join(' ', words)} returned {proc.ExitCode}: {text}");
    return text;
}
