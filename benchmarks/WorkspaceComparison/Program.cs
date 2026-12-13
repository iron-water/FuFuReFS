using System.Diagnostics;
using System.Globalization;
using FuFuReFS;

// Run the same client on each OS. The timed workload uses only local paths.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (OperatingSystem.IsWindows() && args is ["--check-refs", var drive])
{
    RefsChecks.Run(Path.GetFullPath(drive));
    return;
}
bool layer = args is ["--layerfs", _, _] && OperatingSystem.IsLinux();
if (!layer && !(args is ["--refs", _] && OperatingSystem.IsWindows()))
    throw new ArgumentException("Use --refs <ReFS parent> on Windows or --layerfs <ext4 parent> <CLI path> on Linux.");
string parent = Path.GetFullPath(args[1]);
if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
string root = Path.Combine(parent, "ff-" + Guid.NewGuid().ToString("N")[..16]);
string home = Path.Combine(root, "data");
Console.Error.WriteLine($"{Environment.OSVersion}, .NET {Environment.Version}, CPUs {Environment.ProcessorCount}, temporary root {root}");
if (OperatingSystem.IsLinux()) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
else Directory.CreateDirectory(root);

var buffer = new byte[4 * 1024 * 1024];
var sourceStamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
bool finished = false;
try
{
    if (layer)
    {
        Cli("home", "init");
        Cli("store", "create", "bench");
    }
    else
    {
        var caps = ReFS.Probe(root);
        if (!caps.SupportsBlockCloning) throw new NotSupportedException(caps.UnavailableReason);
        Console.Error.WriteLine($"ReFS cluster {caps.ClusterBytes}, Dev Drive {caps.IsDevDrive}, workers {new CloneOptions().MaxParallelism}");
    }
    Console.WriteLine("engine,files,bytesPerFile,iteration,stage,ms");
    Run(1000, 1024);
    Run(10000, 1024);
    Run(10000, 8192);
    Run(16, 4 * 1024 * 1024);
    finished = true;
}
finally
{
    if (!layer) ReFS.DeleteDirectory(root);
    else if (finished)
    {
        // A host daemon stays alive after unmount. Only retire this private benchmark Store once idle.
        Thread.Sleep(TimeSpan.FromSeconds(16));
        Cli("store", "remove", "bench");
        Directory.Delete(root, true);
    }
    else Console.Error.WriteLine($"Inspect the isolated home and mounts before cleaning {root}");
}

void Run(int count, int bytes)
{
    string project = $"bench/p{count}x{bytes}";
    string src = Path.Combine(root, "source"), dst = Path.Combine(root, "work"), alt = Path.Combine(root, "out");
    var names = Enumerable.Range(0, count).Select(i => Path.Combine($"d{i / 100:D3}", $"f{i:D5}")).ToArray();
    var paths = names.Select(n => Path.Combine(dst, n)).ToArray();
    var random = new Random(count + bytes);
    var data = new byte[count][];
    for (int i = 0; i < count; i++)
    {
        string path = Path.Combine(src, names[i]);
        if (i % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        random.NextBytes(data[i] = new byte[bytes]);
        File.WriteAllBytes(path, data[i]);
        File.SetLastWriteTimeUtc(path, sourceStamp);
    }
    int round = -1;
    if (layer) Measure("import", () => Cli("project", "init", project, src));
    int edits = Math.Min(count, 100);
    int[] indices = Enumerable.Range(0, edits).Select(i => i * count / edits).ToArray();
    for (round = 0; round <= 5; round++)
    {
        string branch = $"b{count}x{bytes}r{round}";
        string workspace = "host:" + branch;
        if (layer)
        {
            Directory.CreateDirectory(dst);
            Measure("fork", () => Cli("branch", "fork", project, branch));
            Measure("mount", () => Cli("workspace", "mount", project, branch, "--host", "--path", dst));
        }
        else
        {
            CloneReport report = default;
            Measure("clone", () => report = ReFS.CloneDirectory(src, dst));
            if (report.Files != count || report.ClonedBytes + report.CopiedBytes != (long)count * bytes)
                throw new InvalidDataException("Unexpected clone accounting");
            if (round == 0) Console.Error.WriteLine($"{count} x {bytes}: cloned={report.ClonedBytes}, copied={report.CopiedBytes}, limit={report.ReferenceLimitFallbacks}");
        }
        try
        {
            Measure("first", () => Read(0, 1, paths));
            Measure("next99", () => Read(1, edits, paths));
            Measure("rest", () => Read(edits, count, paths));
            Measure("reread", () => Read(0, count, paths));
            if (!layer) Sync(0);
            Measure("write1", () => Write(1, 1));
            if (layer) Measure("commit1", () => Cli("workspace", "commit", workspace, "-m", "one"));
            else Sync(1);
            Measure("writeBatch", () => Write(edits, 2));
            if (layer) Measure("commitBatch", () => Cli("workspace", "commit", workspace, "-m", "batch"));
            else Sync(edits);
            foreach (int i in indices)
            {
                using var stream = File.OpenRead(paths[i]);
                if (stream.ReadByte() != (layer ? data[i][0] ^ 2 : data[i][0])) throw new InvalidDataException(paths[i]);
            }
        }
        finally
        {
            if (layer) Measure("unmount", () => Cli("workspace", "unmount", workspace, "--discard"));
            else Measure("delete", () => ReFS.DeleteDirectory(dst));
        }
        if (layer) Measure("export", () => Cli("project", "export", project, alt));
        else Measure("physical", () => ReFS.CloneDirectory(src, alt, new() { Mode = CloneMode.PhysicalCopy }));
        var other = names.Select(n => Path.Combine(alt, n)).ToArray();
        Measure("nativeRead", () => Read(0, count, other));
        if (layer) Directory.Delete(alt, true);
        else ReFS.DeleteDirectory(alt);
        if (!layer && count >= 1000)
        {
            Measure("subtree100", () => ReFS.CloneDirectory(Path.Combine(src, "d000"), alt));
            ReFS.DeleteDirectory(alt);
        }
    }
    Directory.Delete(src, true);

    void Read(int begin, int end, string[] files)
    {
        for (int i = begin; i < end; i++)
        {
            using var stream = File.OpenRead(files[i]);
            var span = buffer.AsSpan(0, bytes);
            stream.ReadExactly(span);
            if (!span.SequenceEqual(data[i]) || stream.Length != bytes) throw new InvalidDataException(files[i]);
        }
    }

    void Write(int n, int mask)
    {
        for (int j = 0; j < n; j++)
        {
            int i = indices[j];
            using var stream = File.Open(paths[i], FileMode.Open, FileAccess.Write);
            stream.WriteByte((byte)(data[i][0] ^ mask));
        }
    }

    void Sync(int n)
    {
        SyncReport result = default;
        Measure(n == 0 ? "sync0" : n == 1 ? "sync1" : "syncBatch", () => result = ReFS.SyncDirectory(src, dst));
        if (result.Files != n || result.UnchangedFiles != count - n) throw new InvalidDataException(result.ToString());
    }

    void Measure(string stage, Action action)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"{(layer ? "layerfs" : "refs")},{count},{bytes},{round},{stage},{ms:F4}");
    }
}

void Cli(params string[] arguments)
{
    var start = new ProcessStartInfo(Path.GetFullPath(args[2])) { UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = root };
    foreach (string arg in arguments) start.ArgumentList.Add(arg);
    start.Environment.Remove("LAYERFS_BUILD");
    start.Environment["LAYERFS_ROOT"] = home;
    start.Environment["LAYERFS_CALLER"] = "fufubench";
    start.Environment["LAYERFS_TEST_HOST_IDLE_MS"] = "15000";
    using var proc = Process.Start(start)!;
    string output = proc.StandardOutput.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0) throw new IOException($"layerfs {string.Join(' ', arguments)} failed ({proc.ExitCode}) {output}");
}
