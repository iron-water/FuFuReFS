using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is not [var root, var planPath] || Path.GetPathRoot(Path.GetFullPath(root)) != @"R:\")
    throw new ArgumentException("LargeFileBlocks <private R: run directory> <LayerPair plan.json>");
var plan = File.ReadAllBytes(planPath);
if (Convert.ToHexString(SHA256.HashData(plan)) != "78993B6FBD60B3D7E81A2F9E0767EDFDBDA573C4498335CF80ACEE34067E2F69")
    throw new InvalidDataException("Unreviewed shell commands");
var jobs = JsonSerializer.Deserialize<Job[]>(plan, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
    .Where(j => j.Suite == "large-file-edit").ToArray();
if (jobs.Length != 10) throw new InvalidDataException();
const int block = 65536;
Console.WriteLine("case,size,block_bytes,order,seed_index_ms,workspace_ms,exec_ms,scan_bytes,whole_hash_bytes,block_hash_bytes,hash_bytes,whole_sha_ms,block_sha_ms,new_bytes,reused_bytes,ranges,capture_ms,rebuild_ms,round_ms,sha256,tree_sha256");
int row = 0;
foreach (var job in jobs)
{
    string input = Path.Combine(root, "inputs", job.Input), seed = Path.Combine(input, "big");
    string dir = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
    string big = Path.Combine(dir, "big"), patch = Path.Combine(dir, "patch");
    if (Tree(Hash(seed), Path.Combine(input, "patch")) != job.Before) throw new InvalidDataException(job.Input);
    long start = Stopwatch.GetTimestamp();
    var index = Index(seed);
    double seedMs = Elapsed(start);
    start = Stopwatch.GetTimestamp();
    Clone(seed, big);
    File.Copy(Path.Combine(input, "patch"), patch);
    double workspace = Elapsed(start);
    start = Stopwatch.GetTimestamp();
    Edit(dir, job);
    double exec = Elapsed(start);
    if (Directory.GetFileSystemEntries(dir).Length != 2) throw new InvalidDataException(dir);
    int order = 0;
    foreach (int width in row++ % 4 is 0 or 3 ? new[] { 0, block } : new[] { block, 0 })
    {
        string delta = Path.Combine(dir, $"delta-{width}"), output = Path.Combine(dir, $"output-{width}");
        start = Stopwatch.GetTimestamp();
        var result = Capture(big, delta, width, index);
        double capture = Elapsed(start);
        long rebuildStart = Stopwatch.GetTimestamp();
        using (var old = File.OpenHandle(seed))
        using (var added = File.OpenHandle(delta))
        using (var target = Create(output, result.Bytes))
        {
            long offset = 0;
            foreach (var range in result.Ranges)
            {
                Duplicate(range.Reused ? old : added, target, range.From, offset, range.Length);
                offset += range.Length;
            }
            if (offset != result.Bytes) throw new InvalidDataException();
        }
        double rebuild = Elapsed(rebuildStart);
        double round = workspace + exec + Elapsed(start);
        long stored = new FileInfo(delta).Length;
        string tree = Tree(result.Hash, patch);
        if (tree != job.After || !Hash(output).AsSpan().SequenceEqual(result.Hash) || stored + result.Reused != result.Bytes)
            throw new InvalidDataException(job.Case);
        long extra = width == 0 ? 0 : result.Bytes;
        Console.WriteLine($"{job.Case},{job.Size},{width},{++order},{(width == 0 ? 0 : seedMs):F4},{workspace:F4},{exec:F4},{result.Bytes},{result.Bytes},{extra},{result.Bytes + extra},{result.WholeMs:F4},{result.BlockMs:F4},{stored},{result.Reused},{result.Ranges.Count},{capture:F4},{rebuild:F4},{round:F4},{Convert.ToHexString(result.Hash)},{tree}");
    }
    Directory.Delete(dir, true);
}

static double Elapsed(long t) => Stopwatch.GetElapsedTime(t).TotalMilliseconds;
static byte[] Hash(string path)
{
    using var stream = File.OpenRead(path);
    return SHA256.HashData(stream);
}
static string Tree(byte[] big, string patch) => Convert.ToHexString(SHA256.HashData(
    [.. "F big\n"u8, .. big, .. "F patch\n"u8, .. Hash(patch)])).ToLowerInvariant();

static void Edit(string dir, Job job)
{
    var start = new ProcessStartInfo(@"C:\Program Files\Git\bin\bash.exe")
    {
        WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true,
        ArgumentList = { "--noprofile", "--norc", "-c", "export PATH=/usr/bin:$PATH; python3() { python.exe \"$@\"; }; " + job.Command }
    };
    foreach (var key in start.Environment.Keys.Where(k => k is "BASH_ENV" or "ENV" or "CDPATH" || k.StartsWith("BASH_FUNC_", StringComparison.Ordinal)).ToArray())
        start.Environment.Remove(key);
    start.Environment["MSYS2_ARG_CONV_EXCL"] = "*";
    using var process = Process.Start(start)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    if (!process.WaitForExit(checked((int)(job.Budget * 1000))))
    {
        process.Kill(true);
        throw new TimeoutException(job.Case);
    }
    if (process.ExitCode != 0 || stdout.GetAwaiter().GetResult().Length != 0) throw new IOException(job.Case);
}

static Dictionary<string, long> Index(string seed)
{
    var index = new Dictionary<string, long>();
    using var file = File.OpenRead(seed);
    byte[] buffer = new byte[block];
    while (file.Position < file.Length)
    {
        long offset = file.Position;
        file.ReadExactly(buffer);
        index.TryAdd(Convert.ToHexString(SHA256.HashData(buffer)), offset);
    }
    return index;
}

static CaptureResult Capture(string big, string delta, int width, Dictionary<string, long> index)
{
    using var source = File.OpenRead(big);
    using var added = File.OpenHandle(delta, FileMode.CreateNew, FileAccess.ReadWrite);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var ranges = new List<Extent>();
    byte[] buffer = new byte[block];
    double wholeMs = 0, blockMs = 0;
    long stored = 0, reused = 0;
    while (source.Position < source.Length)
    {
        var data = buffer.AsSpan(0, (int)Math.Min(block, source.Length - source.Position));
        source.ReadExactly(data);
        long t = Stopwatch.GetTimestamp();
        hash.AppendData(data);
        wholeMs += Elapsed(t);
        long from = 0;
        bool hit = false;
        if (width != 0)
        {
            t = Stopwatch.GetTimestamp();
            var key = SHA256.HashData(data);
            blockMs += Elapsed(t);
            hit = index.TryGetValue(Convert.ToHexString(key), out from);
        }
        if (hit) reused += data.Length;
        else { from = stored; stored += data.Length; }
        if (ranges.Count > 0 && ranges[^1] is var last && last.Reused == hit && last.From + last.Length == from)
            ranges[^1] = last with { Length = last.Length + data.Length };
        else ranges.Add(new(hit, from, data.Length));
    }
    long finish = Stopwatch.GetTimestamp();
    byte[] digest = hash.GetHashAndReset();
    wholeMs += Elapsed(finish);
    RandomAccess.SetLength(added, stored);
    long offset = 0;
    foreach (var range in ranges)
    {
        if (!range.Reused) Duplicate(source.SafeFileHandle, added, offset, range.From, range.Length);
        offset += range.Length;
    }
    return new(source.Position, digest, ranges, reused, wholeMs, blockMs);
}

static SafeFileHandle Create(string path, long length)
{
    var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite);
    RandomAccess.SetLength(handle, length);
    return handle;
}
static void Clone(string seed, string big)
{
    using var source = File.OpenHandle(seed);
    long size = RandomAccess.GetLength(source);
    using var target = Create(big, size);
    Duplicate(source, target, 0, 0, size);
}
static void Duplicate(SafeFileHandle source, SafeFileHandle target, long from, long to, long bytes)
{
    var input = new CloneData { Source = source.DangerousGetHandle(), From = from, To = to, Bytes = bytes };
    if (!DeviceIoControl(target, 0x00098344, ref input, Marshal.SizeOf<CloneData>(), 0, 0, out _, 0))
        throw new Win32Exception(Marshal.GetLastWin32Error());
    GC.KeepAlive(source);
}
[DllImport("kernel32.dll", SetLastError = true)]
static extern bool DeviceIoControl(SafeFileHandle target, uint code, ref CloneData input, int size, nint output, int length, out int returned, nint overlapped);
struct CloneData { public nint Source; public long From, To, Bytes; }
record Job(string Suite, string Case, string Size, string Input, string Command, double Budget, string Before, string After);
readonly record struct Extent(bool Reused, long From, long Length);
record CaptureResult(long Bytes, byte[] Hash, List<Extent> Ranges, long Reused, double WholeMs, double BlockMs);
