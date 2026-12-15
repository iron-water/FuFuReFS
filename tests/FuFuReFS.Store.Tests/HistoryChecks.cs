using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

internal static class HistoryChecks
{
    public static void Run(string root)
    {
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
        string P(string name) => Path.Combine(root, name);
        Directory.CreateDirectory(P("source"));
        File.WriteAllText(P("source/a"), "v0");
        File.WriteAllText(P("source/b"), "original");
        File.WriteAllText(P("source/carried"), "shared");
        var s = SnapshotStore.Open(P("store"), new() { CompactEvery = 2 });
        var start = s.Initialize("trunk", P("source"));
        using var w = s.Fork("trunk", P("left"));
        File.WriteAllText(P("left/a"), "v1");
        var delta = w.Checkpoint().Id;
        File.WriteAllText(P("left/a"), "v2");
        var pivot = w.Checkpoint().Id;
        Check(s.GetRevision(pivot) is { StorageParent: null, Depth: 0 } p && p.LogicalParents.Single() == delta &&
            p.CreatedUtc.Kind == DateTimeKind.Utc, "compaction keeps logical history");
        Check(s.Publish(w, "trunk", start).Published, "compact head");
        using var other = s.Fork(pivot, P("right"));
        File.WriteAllText(P("left/a"), "v3");
        File.WriteAllText(P("right/b"), "right");
        var a = w.Checkpoint().Id;
        var b = other.Checkpoint().Id;
        s.Publish(w, "trunk", pivot);
        var result = s.Publish(other, "trunk", a, new());
        w.Destroy(); other.Destroy();
        s.CollectGarbage();
        var head = result.Head;
        Check(result.Published && s.GetRevision(head).LogicalParents.SequenceEqual([b, a]) &&
            s.GetRevision(delta).LogicalParents.Single() == start && s.FindMergeBase(a, b) == pivot &&
            s.FindMergeBase(head, a) == a && s.GetRevision(start).LogicalParents.Count == 0,
            "GC follows both parents across compacted generations");
        var dry = s.CollectGarbage(new() { KeepLast = 1, DryRun = true });
        Check(dry.ExpiredSnapshots == 5 && !s.GetRevision(start).DataReclaimed, "dry-run retention is non-mutating");
        s.CollectGarbage(new() { KeepLast = 1, RetentionWindow = TimeSpan.FromHours(1) });
        Check(!s.GetRevision(start).DataReclaimed, "retention window extends graph distance");
        s.Pin(delta);
        var expired = s.CollectGarbage(new() { KeepLast = 1 });
        long StoredBytes() => Directory.EnumerateFiles(P("store/generations"), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Check(expired.RemainingBytes == StoredBytes(), "retention accounting includes expiration markers");
        s.Unpin(delta);
        Check(s.GetRevision(start).DataReclaimed && !s.GetRevision(delta).DataReclaimed &&
            s.Manifest(start).FileCount == 3 && !File.Exists(P($"store/generations/{start}/files/a")) &&
            File.Exists(P($"store/generations/{start}/files/carried")), "expire old bytes independently of inherited files and pinned deltas");
        try { using var invalid = s.Fork(start, P("expired")); throw new Exception("expired fork"); }
        catch (InvalidOperationException) { Check(!Directory.Exists(P("expired")), "expired history cannot materialize a partial fork"); }
        Check(s.PlanBackup().Metadata.Any(x => x.EndsWith("data.reclaimed", StringComparison.Ordinal)), "backup includes reclamation state");
        using var open = s.Fork("trunk", P("open"));
        var next = open.Checkpoint().Id;
        Check(s.Publish(open, "trunk", head).Published, "publish delta before cutting history");
        var cut = s.CollectGarbage(new() { CurrentOnly = true });
        Check(cut.RemainingBytes == StoredBytes(), "retention accounting includes rewritten manifests");
        Check(s.GetRevision(next) is { HistoryTruncated: true, Depth: 0, LogicalParents.Count: 0 } &&
            Directory.GetFiles(P("store/generations"), "manifest.bin", SearchOption.AllDirectories).Length == 1,
            "current-only GC keeps just the live manifest");
        using (var content = new StreamReader(s.OpenRead(next, "carried"))) Check(content.ReadToEnd() == "shared", "owner data outlives its manifest");
        var follow = open.Checkpoint().Id;
        Check(s.GetRevision(follow).Depth == 1 && s.Manifest(follow).FileCount == 3, "open writer rebases storage after truncation");
        var unrelated = s.Initialize("other", P("source"));
        try { s.FindMergeBase(unrelated, follow); throw new Exception("missing cut marker"); }
        catch (InvalidOperationException e) when (e.Message.Contains("truncated")) { Check(true, "truncated ancestry fails closed"); }
        open.Destroy();
        var legacy = P("v1");
        Directory.CreateDirectory(legacy);
        string platform = OperatingSystem.IsWindows() ? "Windows" : "Unix";
        File.WriteAllText(Path.Combine(legacy, "format"), JsonSerializer.Serialize("FuFuReFS.Store/1/" + platform));
        // A v1 backup can include the bytes of an owner without a manifest for that owner.
        var owner = Directory.CreateDirectory(Path.Combine(legacy, "generations", pivot.Value, "files"));
        var retained = Path.Combine(owner.FullName, "retained");
        File.WriteAllBytes(retained, "from-v1"u8.ToArray());
        var original = new TreeEntry("retained", EntryKind.File, 7, File.GetLastWriteTimeUtc(retained).Ticks,
            Sha256: Convert.ToHexString(SHA256.HashData("from-v1"u8)));
        void Old(GenerationId id, GenerationId? parent)
        {
            var dir = Directory.CreateDirectory(Path.Combine(legacy, "generations", id.Value));
            object[] updates = parent == null ? [new { Entry = original, Owner = pivot, Attributes = FileAttributes.Normal, Policy = EntryPolicy.Track }] : [];
            var old = new { Id = id, Parent = parent, Depth = parent == null ? 0 : 1, PolicyVersion = "1", Updates = updates, Removed = Array.Empty<string>() };
            using var data = new MemoryStream();
            using (var zip = new BrotliStream(data, CompressionLevel.Fastest, true)) JsonSerializer.Serialize(zip, old);
            using var file = File.Create(Path.Combine(dir.FullName, "manifest.bin"));
            file.Write("FFGEN\x01"u8); file.Write(SHA256.HashData(data.ToArray())); file.Write(data.ToArray());
        }
        Old(start, null); Old(delta, start);
        var v2 = SnapshotStore.Open(legacy);
        Check(v2.GetRevision(start).HistoryTruncated && v2.GetRevision(delta).LogicalParents.Single() == start &&
            v2.GetRevision(delta).StorageParent == start && v2.Manifest(delta).FileCount == 1, "v1 upgrade retains provable edges only");
        v2.CreateBranch("migrated", delta);
        v2.CollectGarbage();
        using (var reader = new StreamReader(v2.OpenRead(delta, "retained")))
            Check(reader.ReadToEnd() == "from-v1" && v2.PlanBackup().Files.Count == 1,
                "v1 payload-only owners survive migration, GC and backup");
        File.WriteAllText(Path.Combine(legacy, "format"), JsonSerializer.Serialize($"FuFuReFS.Store/2/{platform}/migrating"));
        Check(SnapshotStore.Open(legacy).FindMergeBase(start, delta) == start, "interrupted upgrade is resumable");
        string marker = P("store/format");
        string format = JsonSerializer.Serialize("FuFuReFS.Store/2/" + platform);
        Check(File.ReadAllText(marker) == format && File.ReadAllText(P("store/locks/gc")) == "1",
            "bootstrap writes canonical v2 JSON");
        File.WriteAllText(marker, " " + format + "\n");
        Check(SnapshotStore.Open(P("store")).Head("trunk") == next, "noncanonical valid v2 marker reopens");
        File.WriteAllText(marker, format.Replace("/2/", "/9/"));
        try { SnapshotStore.Open(P("store")); throw new Exception("accepted unexpected version"); }
        catch (InvalidDataException) { Check(true, "same-length incompatible store format rejected"); }
        finally { File.WriteAllText(marker, format); }
    }
}
