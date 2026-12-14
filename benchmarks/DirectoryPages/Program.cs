using System.Diagnostics;
using System.Text.Json;
using FuFuReFS.Store;

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}
static void Log(object result) => Console.WriteLine(JsonSerializer.Serialize(result));
static Row[] Reference(SnapshotStore store, GenerationId id)
{
    using var data = new MemoryStream();
    store.ExportJsonLines(id, data);
    data.Position = 0;
    using var reader = new StreamReader(data);
    List<Row> rows = [];
    while (reader.ReadLine() is string line) rows.Add(JsonSerializer.Deserialize<Row>(line)!);
    return rows.ToArray();
}
static long Save(string file, Root root)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(root);
    File.WriteAllBytes(file, [..System.Security.Cryptography.SHA256.HashData(bytes), ..bytes]);
    return bytes.Length + 32;
}
static Root Load(string file)
{
    var bytes = File.ReadAllBytes(file);
    Check(bytes.Length >= 32 && System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(32)).AsSpan().SequenceEqual(bytes.AsSpan(0, 32)), "Root checksum");
    return JsonSerializer.Deserialize<Root>(bytes.AsSpan(32))!;
}
static void Verify(string file, string pages, SnapshotStore store, GenerationId id)
{
    var root = Load(file);
    Check(JsonSerializer.Serialize(root.Revision) == JsonSerializer.Serialize(store.GetRevision(id)), "Ancestry mismatch");
    Check(new Pages(pages).Export(root.Page).SequenceEqual(Reference(store, id)), "Export mismatch");
}
static void History(string dir)
{
    var source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
    var pages = Directory.CreateDirectory(Path.Combine(dir, "pages")).FullName;
    var db = Path.Combine(dir, "store");
    var store = SnapshotStore.Open(db);
    Directory.CreateDirectory(Path.Combine(source, "shared"));
    File.WriteAllText(Path.Combine(source, "shared", "base"), "base");
    var first = store.Initialize("main", source);
    GenerationId merge;
    using (var left = store.Fork(first, Path.Combine(dir, "left")))
    using (var right = store.Fork(first, Path.Combine(dir, "right")))
    {
        File.WriteAllText(Path.Combine(left.Root, "a"), "left");
        File.WriteAllText(Path.Combine(right.Root, "b"), "right");
        var a = left.Checkpoint().Id;
        var b = right.Checkpoint().Id;
        Check(store.Publish(left, "main", first).Published, "Publish");
        var result = store.Publish(right, "main", a, new MergeRules());
        Check(result.Published, "Merge");
        merge = result.Head;
        var parents = store.GetRevision(merge).LogicalParents;
        Check(parents.Count == 2 && parents.Contains(a) && parents.Contains(b), "Two parents");
        foreach (var id in new[] { first, a, b, merge })
        {
            var file = Path.Combine(dir, id.Value);
            Save(file, new(store.GetRevision(id), new Pages(pages).Import(Reference(store, id))));
            Verify(file, pages, SnapshotStore.Open(db), id);
        }
    }
    var head = Path.Combine(dir, merge.Value);
    var before = Load(head);
    var cut = before.Revision with { StorageParent = null, LogicalParents = [], Depth = 0, HistoryTruncated = true };
    Save(head, before with { Revision = cut });
    foreach (var id in before.Revision.LogicalParents.Append(first)) File.Delete(Path.Combine(dir, id.Value));
    var removed = new Pages(pages).Sweep(Load(head).Page);
    var gc = store.CollectGarbage(new() { CurrentOnly = true, KeepClosedWorkspaces = false });
    Check(removed > 0 && gc.TruncatedSnapshots > 0, "No collection");
    var reopened = SnapshotStore.Open(db);
    Verify(head, pages, reopened, reopened.Head("main"));
    foreach (var (name, expected) in new[] { ("a", "left"), ("b", "right"), (@"shared\base", "base") })
    {
        using var reader = new StreamReader(reopened.OpenRead(merge, name));
        Check(reader.ReadToEnd() == expected, "GC content");
    }
    Log(new { test = "history", before.Revision.StorageParent, before.Revision.LogicalParents, gc, removed, verified = true });
}
static void N1(string dir, int count)
{
    var source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
    var pages = Directory.CreateDirectory(Path.Combine(dir, "pages")).FullName;
    var db = Path.Combine(dir, "store");
    var head = Path.Combine(dir, "head");
    for (int i = 0; i < count; i++)
    {
        string bucket = Path.Combine(source, "tree", $"d{i / 100:D3}");
        if (i % 100 == 0) Directory.CreateDirectory(bucket);
        File.WriteAllText(Path.Combine(bucket, $"f{i:D5}"), $"tiny-{i:D5}\n");
    }
    var store = SnapshotStore.Open(db);
    var initial = store.Initialize("main", source);
    var original = Reference(store, initial);
    Check(original.All(r => !r.Entry.InternalAbsolute && r.Entry.LinkTarget == null), "Links require re-evaluation");
    var seed = new Pages(pages);
    var first = seed.Import(original);
    var initialHeader = Save(head, new(store.GetRevision(initial), first));
    var old = new Pages(pages);
    Check(old.Export(Load(head).Page).SequenceEqual(original), "Initial export");
    using var ws = store.Attach("main", source);
    Directory.Move(Path.Combine(source, "tree"), Path.Combine(source, "tree2"));
    var timer = Stopwatch.StartNew();
    var checkpoint = ws.Checkpoint();
    double checkpointMs = timer.Elapsed.TotalMilliseconds;
    var id = checkpoint.Id;
    var revision = store.GetRevision(id);
    long Size(GenerationId generation) => new FileInfo(Path.Combine(db, "generations", generation.Value, "manifest.bin")).Length;
    var writer = new Pages(pages);
    timer.Restart();
    var next = writer.Rename(Load(head).Page, "tree", "tree2");
    var header = Save(head, new(revision, next));
    var renameMs = timer.Elapsed.TotalMilliseconds;
    timer.Restart();
    var manifest = SnapshotStore.Open(db).Manifest(id);
    var reopenMs = timer.Elapsed.TotalMilliseconds;
    var expected = Reference(store, id);
    var current = new Pages(pages);
    var exported = current.Export(Load(head).Page);
    Check(exported.SequenceEqual(expected) && manifest.Entries.SequenceEqual(exported.Select(r => r.Entry)), "N1 export");
    int shared = current.Seen.Intersect(old.Seen).Count();
    Check(shared == old.Seen.Count - 1 && writer.Written == 1 && checkpoint.ChangedPaths == 2 * expected.Length, "N1 sharing");
    Log(new { test = "rename", count, entries = expected.Length, checkpoint, checkpointMs, reopenMs,
        initialV2Bytes = Size(initial), deltaV2Bytes = Size(id), seed.WrittenBytes, initialHeader, seedPages = seed.Written,
        writer.Visited, writer.Written, deltaPageBytes = writer.WrittenBytes, header, shared, renameMs, verified = true });
    var flat = Path.Combine(dir, "flat");
    var bytes = Codec.Encode(expected.Select(r => new Edge(r, null)).ToArray());
    File.WriteAllBytes(flat, bytes);
    Save(flat + ".head", new(revision, Codec.Hash(bytes)));
    foreach (var lookup in new string?[] { null, expected[^1].Entry.RelativePath })
    foreach (var mode in new[] { "binary", "pages", "mapped" })
    {
        var reader = new Pages(pages, mode == "mapped");
        timer.Restart();
        var root = Load(mode == "binary" ? flat + ".head" : head);
        var rows = mode == "binary" ? Codec.Decode(File.ReadAllBytes(flat), root.Page).Select(e => e.Row)
            .Where(r => lookup == null || r.Entry.RelativePath == lookup).ToArray() : reader.Export(root.Page, lookup);
        var ms = timer.Elapsed.TotalMilliseconds;
        Check(rows.SequenceEqual(expected.Where(r => lookup == null || r.Entry.RelativePath == lookup)), "Read mismatch");
        Log(new { test = "reopen", mode, lookup, ms, pages = reader.Seen.Count, entries = mode == "binary" ? expected.Length : reader.Visited,
            bytes = header + (mode == "binary" ? bytes.Length : reader.ReadBytes), verified = true });
    }
    var damaged = Path.Combine(pages, current.Seen.First(p => p != next));
    var data = File.ReadAllBytes(damaged);
    data[^1] ^= 1;
    File.WriteAllBytes(damaged, data);
    try { new Pages(pages).Export(next); }
    catch (InvalidDataException) { Log(new { test = "corruption", rejected = true }); return; }
    throw new InvalidDataException("Corrupt child accepted");
}

Check(new DriveInfo("R").DriveFormat == "ReFS", "Expected R: ReFS");
var sandbox = Path.Combine(@"R:\", "pages05-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
try
{
    Log(new { runtime = Environment.Version.ToString(), sandbox, filesystem = "ReFS" });
    History(Path.Combine(sandbox, "history"));
    N1(Path.Combine(sandbox, "rename"), args is ["--smoke"] ? 200 : 10000);
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    Environment.ExitCode = 1;
}
finally
{
    foreach (string path in Directory.EnumerateFiles(sandbox, "*", SearchOption.AllDirectories))
        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, FileAttributes.Normal);
    Directory.Delete(sandbox, true);
}
