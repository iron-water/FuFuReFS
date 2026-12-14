using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

const string drive = @"R:\";
if (new DriveInfo(drive).DriveFormat != "ReFS") throw new IOException("Expected ReFS");
int cluster = Volume.Cluster(drive);
string root = Path.Combine(drive, "pack05-" + Guid.NewGuid().ToString("N"));
bool formal = args.Length == 2;
string results = Path.GetFullPath(args[0]);
Directory.CreateDirectory(results);
using var csv = new StreamWriter(Path.Combine(results, "raw.csv"), new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write }) { AutoFlush = true };
if (!formal) csv.WriteLine("layout,cluster,count,input_bytes,input_sha256,init_ms,store_allocated,t5_open_ms,t5_create_ms,t5_commit_ms,t5_close_ms,t5_total_ms,fr1_reopen_ms,fr1_cached_index_ms,fork_ms,fork_allocated,gc_ms,gc_written,gc_allocated,edge_clone_bytes,edge_copy_bytes,clone_error,checks");
var random = new Random(505);
var tiny = Enumerable.Range(0, 128).ToDictionary(i => i, i => Bytes(32 + i * 7));
var edge = new Dictionary<int, byte[]> { [0] = Bytes(0), [1] = Bytes(cluster - 1), [2] = Bytes(cluster + 1), [3] = Bytes(2 * cluster) };
string digest = Hash(tiny.Values.SelectMany(x => x).ToArray());
Console.WriteLine($"{DateTimeOffset.Now:O} runtime={Environment.Version} root={root} cluster={cluster}");
Directory.CreateDirectory(root);
try
{
    string input = Path.Combine(root, "input");
    if (!formal) WriteTree(input, tiny);
    string[] layouts = ["tight", "loose", "aligned"];
    string warm = Path.Combine(root, "warm");
    foreach (string layout in layouts)
    {
        string source = Path.Combine(warm, "source"), dest = Path.Combine(warm, "dest");
        WriteTree(source, edge);
        Import(source, dest, layout);
        VerifyStore(dest, layout, edge);
        Fork(dest, layout, Path.Combine(warm, "fork"), true);
        Directory.Delete(warm, true);
    }
    if (formal)
    {
        Formal(input, layouts, Path.GetFullPath(args[1]));
        return;
    }
    foreach (string layout in layouts)
    {
        string dir = Path.Combine(root, layout);
        string store = Path.Combine(dir, "store"), work = Path.Combine(dir, "work"), backup = Path.Combine(dir, "backup");
        double init = Time(() => Import(input, store, layout));
        var index = Open(store, layout);
        File.Copy(Path.Combine(store, "index.json"), Path.Combine(results, layout + ".json"));
        long allocated = Allocation(store);
        double reopen = Time(() => Check(Read(store, layout, Open(store, layout)[42]).SequenceEqual(tiny[42])));
        double cached = Time(() => Check(Read(store, layout, index[42]).SequenceEqual(tiny[42])));
        double fork = Time(() => Fork(store, layout, work, true));
        VerifyTree(work, tiny);
        long forkBytes = Allocation(work);
        Directory.Delete(work, true);

        string commit = Path.Combine(dir, "commit");
        double open = Time(() => Directory.CreateDirectory(work));
        double create = Time(() => WriteTree(work, tiny));
        double capture = Time(() => Import(work, commit, layout));
        double close = Time(() => Directory.Delete(work, true));
        VerifyStore(commit, layout, tiny);

        Directory.CreateDirectory(backup);
        foreach (string file in Directory.GetFiles(store)) File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
        // Retire the full snapshot. Two overlapping references retain a union of 96 entries.
        var head = tiny.Keys.Where(i => i % 2 == 0).ToHashSet();
        var pin = tiny.Keys.Where(i => i < 64).ToHashSet();
        var live = tiny.Where(p => head.Contains(p.Key) || pin.Contains(p.Key)).ToDictionary();
        long written = 0;
        double gc = Time(() =>
        {
            if (layout == "loose")
            {
                foreach (Slice s in index.Where(s => !live.ContainsKey(s.Id))) File.Delete(Data(store, layout, s.Id));
                written = SaveIndex(store, index.Where(s => live.ContainsKey(s.Id)).ToArray());
            }
            else
            {
                string next = Path.Combine(dir, "compact");
                written = Save(next, layout, index.Where(s => live.ContainsKey(s.Id)).Select(s => (s.Id, Read(store, layout, s))));
                Directory.Delete(store, true);
                Directory.Move(next, store);
            }
        });
        VerifyStore(store, layout, live);
        long after = Allocation(store);
        Directory.Delete(store, true);
        Fork(backup, layout, work, false);
        VerifyTree(work, tiny);
        Directory.Delete(work, true);

        string test = Path.Combine(dir, "edges");
        Save(test, layout, edge.Select(p => (p.Key, p.Value)));
        var stats = Fork(test, layout, work, true);
        VerifyTree(work, edge);
        Directory.Delete(work, true);
        Fork(test, layout, work, false);
        VerifyTree(work, edge);
        var slices = Open(test, layout);
        Slice last = slices.Last();
        Reject(() => Read(test, layout, last with { Offset = -1 }));
        Reject(() => Read(test, layout, last with { Offset = long.MaxValue }));
        Reject(() => Read(test, layout, last with { Length = -1 }));
        Reject(() => Read(test, layout, last with { Length = last.Length + 1 }));
        using (var file = File.OpenWrite(Data(test, layout, last.Id)))
        {
            file.Position = last.Offset;
            file.WriteByte((byte)(edge[last.Id][0] ^ 1));
            file.Flush(true);
        }
        Reject(() => Read(test, layout, last));
        Check(Read(test, layout, slices[2]).SequenceEqual(edge[2]));
        string row = FormattableString.Invariant($"{layout},{cluster},{tiny.Count},{tiny.Values.Sum(b => b.Length)},{digest},{init:F4},{allocated},{open:F4},{create:F4},{capture:F4},{close:F4},{open+create+capture+close:F4},{reopen:F4},{cached:F4},{fork:F4},{forkBytes},{gc:F4},{written},{after},{stats.cloned},{edge.Values.Sum(b => b.Length)-stats.cloned},{stats.error},pass");
        csv.WriteLine(row);
        Console.WriteLine(row);
    }
}
finally { Directory.Delete(root, true); }

byte[] Bytes(int size) { var data = new byte[size]; random.NextBytes(data); return data; }
static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
static double Time(Action action) { var timer = Stopwatch.StartNew(); action(); return timer.Elapsed.TotalMilliseconds; }
static long Allocation(string path) => Directory.GetFiles(path).Sum(Volume.Allocated);
static void Check(bool ok) { if (!ok) throw new InvalidDataException(); }
static void Reject(Action action)
{
    try { action(); } catch (InvalidDataException) { return; }
    throw new Exception("Invalid slice accepted");
}
static string Data(string path, string layout, int id) => Path.Combine(path, layout == "loose" ? id.ToString() : "pack");
static void WriteTree(string path, Dictionary<int, byte[]> expected)
{
    Directory.CreateDirectory(path);
    foreach (var (id, bytes) in expected) File.WriteAllBytes(Path.Combine(path, id.ToString()), bytes);
}
static void VerifyTree(string path, Dictionary<int, byte[]> expected)
{
    Check(Directory.GetFileSystemEntries(path).Length == expected.Count);
    foreach (var (id, bytes) in expected) Check(File.ReadAllBytes(Path.Combine(path, id.ToString())).SequenceEqual(bytes));
}
void VerifyStore(string path, string layout, Dictionary<int, byte[]> expected)
{
    var entries = Open(path, layout);
    Check(entries.Select(s => s.Id).SequenceEqual(expected.Keys));
    foreach (var s in entries) Check(Read(path, layout, s).SequenceEqual(expected[s.Id]));
    Check(Directory.GetFiles(path).Length == (layout == "loose" ? entries.Length + 1 : 2));
}
void Import(string path, string store, string layout) => Save(store, layout, Directory.GetFiles(path)
    .Select(f => (id: int.Parse(Path.GetFileName(f)), file: f)).OrderBy(p => p.id).Select(p => (p.id, File.ReadAllBytes(p.file))));
static long SaveIndex(string path, Slice[] entries)
{
    using var file = File.Create(Path.Combine(path, "index.json"));
    JsonSerializer.Serialize(file, entries);
    file.Flush(true);
    return file.Length;
}
long Save(string path, string layout, IEnumerable<(int id, byte[] bytes)> files)
{
    Directory.CreateDirectory(path);
    var entries = new List<Slice>();
    long written = 0;
    using (var pack = layout == "loose" ? null : File.Create(Data(path, layout, 0)))
    {
        foreach (var (id, bytes) in files)
        {
            entries.Add(new(id, pack?.Position ?? 0, bytes.Length, Hash(bytes)));
            using var loose = pack == null ? File.Create(Data(path, layout, id)) : null;
            (pack ?? loose!).Write(bytes);
            loose?.Flush(true);
            written += bytes.Length;
            if (layout == "aligned" && bytes.Length % cluster != 0)
            {
                int padding = cluster - bytes.Length % cluster;
                pack!.Write(new byte[padding]);
                written += padding;
            }
        }
        pack?.Flush(true);
    }
    return written + SaveIndex(path, entries.ToArray());
}
Slice[] Open(string path, string layout)
{
    var entries = JsonSerializer.Deserialize<Slice[]>(File.ReadAllBytes(Path.Combine(path, "index.json")))!;
    long offset = 0;
    int previous = -1;
    foreach (var entry in entries)
    {
        Check(entry.Id > previous && entry.Offset == offset && entry.Length >= 0);
        previous = entry.Id;
        if (layout != "loose") offset += layout == "tight" ? entry.Length : (entry.Length + (long)cluster - 1) / cluster * cluster;
    }
    if (layout != "loose") Check(new FileInfo(Data(path, layout, 0)).Length == offset);
    return entries;
}
static byte[] Read(string path, string layout, Slice entry)
{
    using var source = File.OpenRead(Data(path, layout, entry.Id));
    return ReadSlice(source, entry);
}
static byte[] ReadSlice(FileStream source, Slice entry)
{
    Check(entry.Offset >= 0 && entry.Length >= 0 && entry.Offset <= source.Length - entry.Length);
    source.Position = entry.Offset;
    byte[] bytes = new byte[entry.Length];
    source.ReadExactly(bytes);
    Check(Hash(bytes) == entry.Sha256);
    return bytes;
}
(int cloned, int error) Fork(string path, string layout, string work, bool clone, bool nested = false)
{
    Directory.CreateDirectory(work);
    int cloned = 0, error = 0;
    using var pack = layout == "loose" ? null : File.OpenRead(Data(path, layout, 0));
    foreach (var entry in Open(path, layout))
    {
        using var loose = pack == null ? File.OpenRead(Data(path, layout, entry.Id)) : null;
        var source = pack ?? loose!;
        var bytes = ReadSlice(source, entry);
        string file = Path.Combine(work, nested ? TinyName(entry.Id) : entry.Id.ToString());
        if (nested && entry.Id % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var target = File.Create(file);
        int failure = 0;
        int prefix = clone ? Volume.Clone(source, target, entry, cluster, out failure) : 0;
        if (failure != 0) error = failure;
        cloned += prefix;
        target.Position = prefix;
        target.Write(bytes.AsSpan(prefix));
        target.Flush(true);
    }
    return (cloned, error);
}
static string TinyName(int i) => $"tree/d{i / 100:D4}/f{i:D6}.dat";
static string T5Name(int i) => $"d{i / 100}/f{i % 100}";

static void Generate(string path, string selector)
{
    var start = new ProcessStartInfo("python") { WorkingDirectory = path, UseShellExecute = false };
    start.ArgumentList.Add("-B");
    start.ArgumentList.Add(Path.GetFullPath("benchmarks/SmallFilePack/formal.py"));
    start.ArgumentList.Add(selector);
    using var process = Process.Start(start)!;
    process.WaitForExit();
    Check(process.ExitCode == 0);
}

static string TreeHash(IEnumerable<(string name, byte[] bytes)> rows, bool t5)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var entries = rows.ToDictionary(p => p.name, p => SHA256.HashData(p.bytes));
    Check(entries.Count == 10000);
    if (t5) for (int i = 0; i < 100; i++) entries.Add($"d{i}", []);
    foreach (var (name, sha) in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
    {
        string prefix = !t5 ? "" : sha.Length == 0 ? "D " : "F ";
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(prefix + name + "\n"));
        hash.AppendData(sha);
    }
    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
}

void Formal(string input, string[] layouts, string plan)
{
    const string initHash = "935241d565945ddd42c82bca7bb3c5171a83e115ac7eac05a23d9dc8da9fb1d4";
    const string t5Hash = "588ec23be6a7f714860d47f8c6230ab7ceacdce9cac88bf4f8eecb3bcfb31a48";
    var ids = Enumerable.Range(0, 10000).ToArray();
    Directory.CreateDirectory(input);
    Generate(input, "tiny10k");
    var expected = ids.ToDictionary(i => i, i => File.ReadAllBytes(Path.Combine(input, TinyName(i))));
    Check(expected.Values.All(b => b.Length == 1024) && TreeHash(ids.Select(i => (TinyName(i), expected[i])), false) == initHash);
    csv.WriteLine("layout,cluster,tiny_count,tiny_bytes,tiny_sha256,init_ms,store_allocated,read42_reopen_ms,read42_cached_index_ms,fork_ms,fork_allocated,t5_count,t5_bytes,t5_sha256,t5_open_ms,t5_exec_ms,t5_commit_ms,t5_close_ms,t5_total_ms,t5_allocated,gc_live,gc_ms,gc_written,gc_allocated,gc_allocation_delta,checks");
    using var audit = new StreamWriter(Path.Combine(results, "allocation.csv")) { AutoFlush = true };
    audit.WriteLine("layout,stage,kind,logical_bytes,allocation_size,files");
    foreach (string layout in layouts)
    {
        long Measure(string path, string stage)
        {
            long sum = 0;
            var files = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories);
            foreach (var group in files.GroupBy(f => (kind: f.Name is "pack" or "index.json" ? f.Name : "file", f.Length, size: Volume.Allocated(f.FullName))))
            {
                audit.WriteLine($"{layout},{stage},{group.Key.kind},{group.Key.Length},{group.Key.size},{group.Count()}");
                sum += group.Key.size * group.Count();
            }
            return sum;
        }
        long Capture(string source, string destination, bool t5)
        {
            var paths = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(source, f).Replace('\\', '/'));
            Check(paths.Count == ids.Length && Directory.GetDirectories(source, "*", SearchOption.AllDirectories).Length == (t5 ? 100 : 101));
            return Save(destination, layout, ids.Select(i => (i, File.ReadAllBytes(paths[t5 ? T5Name(i) : TinyName(i)]))));
        }
        string dir = Path.Combine(root, layout), store = Path.Combine(dir, "store"), work = Path.Combine(dir, "work"), commit = Path.Combine(dir, "commit");
        Console.WriteLine($"{DateTimeOffset.Now:O} {layout} init");
        double init = Time(() => Capture(input, store, false));
        var index = Open(store, layout);
        double reopen = Time(() => Check(Read(store, layout, Open(store, layout)[42]).SequenceEqual(expected[42])));
        double cached = Time(() => Check(Read(store, layout, index[42]).SequenceEqual(expected[42])));
        long before = Measure(store, "before");
        double fork = Time(() => Fork(store, layout, work, true, true));
        Check(TreeHash(Directory.GetFiles(work, "*", SearchOption.AllDirectories).Select(f => (Path.GetRelativePath(work, f).Replace('\\', '/'), File.ReadAllBytes(f))), false) == initHash);
        long forkBytes = Measure(work, "fork");
        Directory.Delete(work, true);
        Console.WriteLine($"{DateTimeOffset.Now:O} {layout} T5");
        double open = Time(() => Directory.CreateDirectory(work));
        double exec = Time(() => Generate(work, plan));
        double capture = Time(() => Capture(work, commit, true));
        double close = Time(() => Directory.Delete(work, true));
        var saved = Open(commit, layout);
        Check(TreeHash(saved.Select(s => (T5Name(s.Id), Read(commit, layout, s))), true) == t5Hash);
        long t5Allocated = Allocation(commit);
        var live = expected.Where(p => p.Key < 5000 || p.Key % 2 == 0).ToDictionary();
        long written = 0;
        double gc = Time(() =>
        {
            var retained = index.Where(s => live.ContainsKey(s.Id)).ToArray();
            if (layout == "loose")
            {
                foreach (var s in index.Where(s => !live.ContainsKey(s.Id))) File.Delete(Data(store, layout, s.Id));
                written = SaveIndex(store, retained);
            }
            else
            {
                string compact = Path.Combine(dir, "compact");
                written = Save(compact, layout, retained.Select(s => (s.Id, Read(store, layout, s))));
                Directory.Delete(store, true);
                Directory.Move(compact, store);
            }
        });
        VerifyStore(store, layout, live);
        long after = Measure(store, "after");
        string row = FormattableString.Invariant($"{layout},{cluster},{ids.Length},{ids.Length*1024},{initHash},{init:F4},{before},{reopen:F4},{cached:F4},{fork:F4},{forkBytes},{saved.Length},{saved.Sum(s => s.Length)},{t5Hash},{open:F4},{exec:F4},{capture:F4},{close:F4},{open+exec+capture+close:F4},{t5Allocated},{live.Count},{gc:F4},{written},{after},{before-after},pass");
        csv.WriteLine(row);
        Console.WriteLine(row);
        Directory.Delete(dir, true);
    }
}
record Slice(int Id, long Offset, int Length, string Sha256);
