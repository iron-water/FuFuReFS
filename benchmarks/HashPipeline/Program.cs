using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

// Independent controls for section D of docs/design/performance-next.md. No Store or FuFuReFS
// reference: every case is a standalone read, hash, clone or readback primitive on one 100 MiB file.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is not [var root, var csv]) throw new ArgumentException("HashPipeline <private R: run directory> <output csv>");
string dir = Path.GetFullPath(root);
if (Path.GetPathRoot(dir) != @"R:\") throw new ArgumentException("Run directory must be on the R: ReFS volume: " + dir);
if (Directory.Exists(dir)) throw new IOException("Run directory already exists: " + dir);
Directory.CreateDirectory(dir);
string csvPath = Path.GetFullPath(csv);
if (Path.GetDirectoryName(csvPath) is { Length: > 0 } parent) Directory.CreateDirectory(parent);

const int MiB = 1024 * 1024;
const int size = 100 * MiB;
const int iterations = 15;
const int maximumRange = 1 << 30;
const uint duplicateExtents = 0x00098344;
const long cancelAfter = 8L * MiB;
const ulong seed = 0x5EEDD00DCAFEBABEUL;
int[] bufferSizes = [128 * 1024, 512 * 1024, MiB];
if (size % 4096 != 0) throw new InvalidDataException("size must be a multiple of the 4 KiB volume cluster");

string source = Path.Combine(dir, "input.bin");
string cloneDir = Directory.CreateDirectory(Path.Combine(dir, "clone")).FullName;
long createStart = Stopwatch.GetTimestamp();
string reference = CreateInput(source, size, seed);
double createMs = Elapsed(createStart);
byte[] memory = File.ReadAllBytes(source);
if (Hex(SHA256.HashData(memory)) != reference) throw new InvalidDataException("input digest mismatch");

List<Case> cases = [];
foreach (int buffer in bufferSizes)
    cases.AddRange([new("read", buffer), new("hash", buffer), new("read+hash", buffer),
        new("read+hash+prefetch", buffer), new("readback", buffer)]);
cases.AddRange([new("hash-whole", size), new("clone", 0),
    new("cancel-readhash-pre", 128 * 1024), new("cancel-readhash-mid", 128 * 1024),
    new("cancel-clone-pre", 0), new("cancel-clone-mid", 0)]);

long total = Stopwatch.GetTimestamp();
int rows = 0;
using (var writer = new StreamWriter(csvPath, false, new UTF8Encoding(false)) { AutoFlush = true })
{
    writer.WriteLine("case,size,buffer_bytes,phase,iteration,order,elapsed_ms,setup_ms,read_bytes,hash_bytes,clone_bytes,overlapped_reads,sha256,match,cancel_latency_ms,outcome");
    for (int iteration = 0; iteration <= iterations; iteration++)
    {
        var order = Schedule(cases, iteration);
        for (int index = 0; index < order.Count; index++)
        {
            var item = order[index];
            var r = Execute(item, source, cloneDir, memory, reference, size);
            writer.WriteLine(string.Join(',', [
                item.Name, size, item.Buffer, iteration == 0 ? "warmup" : "measured", iteration, index + 1,
                r.Elapsed.ToString("F4"), r.Setup.ToString("F4"), r.Read, r.Hash, r.Cloned, r.Overlapped,
                r.Sha ?? "", r.Match is { } match ? match ? "1" : "0" : "",
                r.CancelLatency is { } latency ? latency.ToString("F4") : "", r.Outcome]));
            rows++;
        }
    }
}
Console.WriteLine($"size={size} seed={seed:X16} reference_sha256={reference} create_ms={createMs:F4} rows={rows} " +
    $"iterations={iterations} total_ms={Elapsed(total):F4} csv={csvPath}");

static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

static string Hex(byte[] digest) => Convert.ToHexString(digest).ToLowerInvariant();

// Rotating start position and reversal keep every case away from a fixed slot across iterations.
static List<Case> Schedule(List<Case> cases, int iteration)
{
    List<Case> order = [.. cases];
    if (iteration % 2 == 1) order.Reverse();
    int shift = iteration * 5 % order.Count;
    return [.. order.Skip(shift), .. order.Take(shift)];
}

// Deterministic content, streamed into the digest so the reference costs no extra read.
static string CreateInput(string path, int size, ulong state)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    byte[] chunk = new byte[MiB];
    using (var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write))
    {
        for (int offset = 0; offset < size; offset += chunk.Length)
        {
            int count = Math.Min(chunk.Length, size - offset);
            Fill(chunk.AsSpan(0, count), ref state);
            RandomAccess.Write(handle, chunk.AsSpan(0, count), offset);
            hash.AppendData(chunk, 0, count);
        }
    }
    return Hex(hash.GetHashAndReset());
}

static ulong Next(ref ulong state)
{
    state += 0x9E3779B97F4A7C15UL;
    ulong z = state;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
}

static void Fill(Span<byte> data, ref ulong state)
{
    int i = 0;
    for (; i + 8 <= data.Length; i += 8) BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(i, 8), Next(ref state));
    if (i < data.Length)
    {
        ulong tail = Next(ref state);
        for (int j = 0; i + j < data.Length; j++) data[i + j] = (byte)(tail >> (8 * j));
    }
}

static Result Execute(Case item, string source, string cloneDir, byte[] memory, string reference, int size)
{
    switch (item.Name)
    {
        case "read":
        {
            byte[] buffer = new byte[item.Buffer];
            long start = Stopwatch.GetTimestamp(), bytes = 0;
            using (var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
            {
                int read;
                while ((read = file.Read(buffer)) > 0) bytes += read;
            }
            return new() { Elapsed = Elapsed(start), Read = bytes };
        }
        case "hash":
        {
            long start = Stopwatch.GetTimestamp(), hashed = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int offset = 0; offset < memory.Length;)
            {
                int count = Math.Min(item.Buffer, memory.Length - offset);
                hash.AppendData(memory, offset, count);
                offset += count;
                hashed += count;
            }
            byte[] digest = hash.GetHashAndReset();
            double elapsed = Elapsed(start);
            string sha = Hex(digest);
            return new() { Elapsed = elapsed, Hash = hashed, Sha = sha, Match = sha == reference };
        }
        case "hash-whole":
        {
            long start = Stopwatch.GetTimestamp();
            byte[] digest = SHA256.HashData(memory);
            double elapsed = Elapsed(start);
            string sha = Hex(digest);
            return new() { Elapsed = elapsed, Hash = memory.Length, Sha = sha, Match = sha == reference };
        }
        case "read+hash":
        {
            var stream = ReadHash(source, item.Buffer, 0);
            string sha = Hex(stream.Digest);
            return new() { Elapsed = stream.Elapsed, Read = stream.Read, Hash = stream.Hashed, Sha = sha, Match = sha == reference };
        }
        case "read+hash+prefetch":
        {
            var stream = Prefetch(source, item.Buffer);
            string sha = Hex(stream.Digest);
            return new()
            {
                Elapsed = stream.Elapsed, Read = stream.Read, Hash = stream.Hashed, Overlapped = stream.Overlapped,
                Sha = sha, Match = sha == reference
            };
        }
        case "clone":
        {
            string target = Target(cloneDir);
            long start = Stopwatch.GetTimestamp();
            long cloned = Clone(source, target, maximumRange, CancellationToken.None);
            double elapsed = Elapsed(start);
            long length = new FileInfo(target).Length;
            File.Delete(target);
            if (cloned != size || length != size) throw new InvalidDataException("clone length mismatch");
            return new() { Elapsed = elapsed, Cloned = cloned };
        }
        case "readback":
        {
            string target = Target(cloneDir);
            long setupStart = Stopwatch.GetTimestamp();
            long cloned = Clone(source, target, maximumRange, CancellationToken.None);
            double setup = Elapsed(setupStart);
            var stream = ReadHash(target, item.Buffer, 0);
            File.Delete(target);
            string sha = Hex(stream.Digest);
            return new()
            {
                Elapsed = stream.Elapsed, Setup = setup, Read = stream.Read, Hash = stream.Hashed,
                Cloned = cloned, Sha = sha, Match = sha == reference
            };
        }
        case "cancel-readhash-pre":
        {
            var stream = ReadHash(source, item.Buffer, 0, preCancelled: true);
            return new()
            {
                Elapsed = stream.Elapsed, Read = stream.Read, Hash = stream.Hashed,
                Outcome = stream.Cancelled ? "cancelled" : "not-cancelled"
            };
        }
        case "cancel-readhash-mid":
        {
            var stream = ReadHash(source, item.Buffer, cancelAfter);
            return new()
            {
                Elapsed = stream.Elapsed, Read = stream.Read, Hash = stream.Hashed,
                CancelLatency = stream.Cancelled ? stream.CancelLatency : null,
                Outcome = stream.Cancelled ? "cancelled" : "not-cancelled"
            };
        }
        case "cancel-clone-pre":
        {
            string target = Target(cloneDir);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            long start = Stopwatch.GetTimestamp(), cloned = 0;
            string outcome = "cancelled";
            try
            {
                cloned = Clone(source, target, maximumRange, cts.Token);
                outcome = "not-cancelled";
            }
            catch (OperationCanceledException) { }
            double elapsed = Elapsed(start);
            long length = new FileInfo(target).Length;
            File.Delete(target);
            if (length != size) outcome = "left-length-" + length;
            return new() { Elapsed = elapsed, Cloned = cloned, Outcome = outcome };
        }
        case "cancel-clone-mid":
        {
            string target = Target(cloneDir);
            using var cts = new CancellationTokenSource();
            long start = Stopwatch.GetTimestamp(), progress = 0, cancelAt = 0;
            string outcome = "cancelled";
            try
            {
                Clone(source, target, size / 4, cts.Token, done =>
                {
                    progress = done;
                    if (cancelAt == 0)
                    {
                        cancelAt = Stopwatch.GetTimestamp();
                        cts.Cancel();
                    }
                });
                outcome = "not-cancelled";
            }
            catch (OperationCanceledException) { }
            double elapsed = Elapsed(start);
            File.Delete(target);
            return new()
            {
                Elapsed = elapsed, Cloned = progress,
                CancelLatency = cancelAt == 0 ? null : Elapsed(cancelAt), Outcome = outcome
            };
        }
        default:
            throw new InvalidOperationException(item.Name);
    }
}

static string Target(string directory) => Path.Combine(directory, Guid.NewGuid().ToString("N"));

// Mirrors TreeManifest.HashFile: unbuffered FileStream, 128 KiB style chunk, cancellation checked
// after each read and before the chunk is hashed.
static StreamResult ReadHash(string path, int bufferBytes, long cancelAfter, bool preCancelled = false)
{
    byte[] buffer = new byte[bufferBytes];
    using var cts = new CancellationTokenSource();
    if (preCancelled) cts.Cancel();
    long start = Stopwatch.GetTimestamp(), read = 0, hashed = 0, cancelledAt = 0;
    try
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count;
        while ((count = file.Read(buffer)) > 0)
        {
            read += count;
            cts.Token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
            hashed += count;
            if (cancelAfter > 0 && hashed >= cancelAfter && cancelledAt == 0)
            {
                cancelledAt = Stopwatch.GetTimestamp();
                cts.Cancel();
            }
        }
        return new(Elapsed(start), read, hashed, hash.GetHashAndReset(), false, 0, 0);
    }
    catch (OperationCanceledException)
    {
        return new(Elapsed(start), read, hashed, [], true, cancelledAt == 0 ? 0 : Elapsed(cancelledAt), 0);
    }
}

// One bounded readahead slot: while the current chunk is hashed, at most one overlapped read fills
// the other buffer. Bytes are hashed strictly in file order.
static StreamResult Prefetch(string path, int bufferBytes) => PrefetchAsync(path, bufferBytes).GetAwaiter().GetResult();

static async Task<StreamResult> PrefetchAsync(string path, int bufferBytes)
{
    byte[] a = new byte[bufferBytes], b = new byte[bufferBytes];
    long start = Stopwatch.GetTimestamp(), read = 0, hashed = 0, overlapped = 0;
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
        FileOptions.Asynchronous | FileOptions.SequentialScan);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    bool useA = true;
    ValueTask<int> pending = file.ReadAsync(a);
    while (true)
    {
        int count = await pending.ConfigureAwait(false);
        if (count == 0) break;
        read += count;
        byte[] current = useA ? a : b, next = useA ? b : a;
        pending = file.ReadAsync(next);
        if (!pending.IsCompleted) overlapped++;
        hash.AppendData(current, 0, count);
        hashed += count;
        useA = !useA;
    }
    return new(Elapsed(start), read, hashed, hash.GetHashAndReset(), false, 0, overlapped);
}

// Mirrors Native.CloneRanges: 1 GiB per FSCTL_DUPLICATE_EXTENTS_TO_FILE call, cancellation only
// between ranges, destination pre-extended to its logical length.
static long Clone(string source, string target, int rangeBytes, CancellationToken ct, Action<long>? onRange = null)
{
    using var input = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read);
    long size = RandomAccess.GetLength(input);
    using var output = File.OpenHandle(target, FileMode.CreateNew, FileAccess.ReadWrite);
    RandomAccess.SetLength(output, size);
    nint handle = input.DangerousGetHandle();
    long cloned = 0;
    while (cloned < size)
    {
        ct.ThrowIfCancellationRequested();
        long count = Math.Min(rangeBytes, size - cloned);
        var range = new Duplicate { Source = handle, From = cloned, To = cloned, Bytes = count };
        if (!DeviceIoControl(output, duplicateExtents, ref range, Marshal.SizeOf<Duplicate>(), 0, 0, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        cloned += count;
        onRange?.Invoke(cloned);
    }
    GC.KeepAlive(input);
    return cloned;
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool DeviceIoControl(SafeFileHandle target, uint code, ref Duplicate input, int size, nint output, int length, out int returned, nint overlapped);

readonly record struct Case(string Name, int Buffer);
readonly record struct StreamResult(double Elapsed, long Read, long Hashed, byte[] Digest, bool Cancelled, double CancelLatency, long Overlapped);

sealed record Result
{
    public double Elapsed { get; init; }
    public double Setup { get; init; }
    public long Read { get; init; }
    public long Hash { get; init; }
    public long Cloned { get; init; }
    public long Overlapped { get; init; }
    public string? Sha { get; init; }
    public bool? Match { get; init; }
    public double? CancelLatency { get; init; }
    public string Outcome { get; init; } = "ok";
}

struct Duplicate
{
    public nint Source;
    public long From, To, Bytes;
}
