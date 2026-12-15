using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

internal static class ReadIndexChecks
{
    public static void Run(string root)
    {
        string P(string name) => Path.Combine(root, name);
        Directory.CreateDirectory(P("source/sub"));
        File.WriteAllText(P("source/a"), "alpha");
        File.WriteAllText(P("source/b"), "beta");
        File.WriteAllText(P("source/sub/c"), "gamma");
        var store = SnapshotStore.Open(P("db"), new() { CollectTimings = true, ReadIndexCacheEntries = 4 });
        var g0 = store.Initialize("main", P("source"));
        string Read(GenerationId id, string path = "a")
        {
            using var reader = new StreamReader(store.OpenRead(id, path));
            return reader.ReadToEnd();
        }
        void ExpectPhases(int loads, int validations)
        {
            var phases = store.TakeTimings();
            long Count(StorePhase phase) => phases.Where(t => t.Phase == phase).Sum(t => t.Calls);
            Check(Count(StorePhase.LoadIndex) == loads && Count(StorePhase.ValidateReadIndex) == validations,
                $"expected {loads} loads and {validations} cache validations");
        }

        // The seed still needs tree validation. Concurrent readers should build it once.
        Parallel.For(0, 4, _ => Check(Read(g0) == "alpha", "concurrent first read"));
        ExpectPhases(1, 3);
        var manifest = store.Manifest(g0);
        Check(ReferenceEquals(manifest, store.Manifest(g0)), "reuse the immutable validated tree");
        ExpectPhases(0, 2);
        var reference = ReFS.CaptureManifest(P("source"), hashContents: true);
        Parallel.For(0, 4, _ => Check(manifest.RootHash == reference.RootHash && manifest.Compare(reference).Count == 0,
            "deferred directory hashes match the eager manifest"));
        var limited = SnapshotStore.Open(store.Root, new() { CollectTimings = true, ReadIndexCacheEntries = 3 });
        for (int i = 0; i < 2; i++) limited.OpenRead(g0, "a").Dispose();
        Check(limited.TakeTimings().Single() is { Phase: StorePhase.LoadIndex, Calls: 2 }, "directories count toward limit");
        Reject<ArgumentOutOfRangeException>(() => SnapshotStore.Open(store.Root, new() { ReadIndexCacheEntries = -1 }));
        Reject<ArgumentOutOfRangeException>(() => SnapshotStore.Open(store.Root, new() { MaxCopyWorkers = -1 }));
        var bounded = SnapshotStore.Open(store.Root, new() { MaxCopyWorkers = 1 });
        Parallel.For(0, 4, i =>
        {
            using var fork = bounded.Fork(g0, P("bounded" + i));
            Check(ReFS.CaptureManifest(fork.Root, true).RootHash == reference.RootHash, "shared worker budget");
            File.WriteAllText(Path.Combine(fork.Root, "b"), i.ToString());
            Check(fork.Checkpoint().ChangedPaths == 1, "fork indices stay private");
            fork.Destroy();
        });
        Check(bounded.Manifest(g0).RootHash == reference.RootHash, "concurrent writers leave the snapshot untouched");

        store.CreateBranch("old", g0);
        using var writer = store.Fork("main", P("writer"));
        using var peer = store.Fork("old", P("peer"));
        store.TakeTimings();
        GenerationId g1 = default;
        var seen = new Dictionary<string, string>();
        store.VisitFiles(g0, (entry, stream) =>
        {
            using var reader = new StreamReader(stream);
            seen.Add(entry.RelativePath.Replace('\\', '/'), reader.ReadToEnd());
            if (seen.Count != 1) return;
            // Hold the old enumerator across mutation of the workspace spare and eviction by another reader.
            Task.Run(() =>
            {
                File.WriteAllText(P("writer/a"), "one");
                g1 = writer.Checkpoint().Id;
                Check(store.Publish(writer, "main", g0).Published, "first publish");
                Check(Read(store.Head("old")) == "alpha" && Read(store.Head("main")) == "one", "branch isolation");
            }).GetAwaiter().GetResult();
        });
        Check(seen.Count == 3 && seen["a"] == "alpha" && seen["b"] == "beta" && seen["sub/c"] == "gamma" &&
              File.ReadAllText(P("peer/a")) == "alpha", "active visitor and peer retain their original generation");
        ExpectPhases(1, 2);
        File.WriteAllText(P("writer/b"), "two");
        var g2 = writer.Checkpoint().Id;
        Parallel.Invoke(() => Check(store.Publish(writer, "main", g1).Published, "second publish"),
            () => Check(Read(g1, "b") == "beta", "previous version"), () => Check(Read(g2, "b") == "two", "next version"));
        writer.Destroy();
        peer.Destroy();
        Check(store.DeleteBranch("old", g0), "drop old reference");
        Check(Read(g2) == "one", "inherited data");
        CheckCorruption(store, g2, g0);
        Check(Read(g0, "sub/c") == "gamma", "cache the data being retired");
        var collector = SnapshotStore.Open(store.Root);
        collector.CollectGarbage(new() { KeepLast = 1 });
        Reject<InvalidOperationException>(() => Read(g0, "sub/c")); // The inherited file is still physically present.
        Reject<InvalidOperationException>(() => store.VisitFiles(g0, (_, _) => throw new Exception("visited reclaimed bytes")));
        Reject<InvalidOperationException>(() => Read(g1));
        Check(store.Manifest(g0).RootHash == reference.RootHash, "retained metadata remains readable without payload access");
        Reject<InvalidOperationException>(() => store.Fork(g0, P("expired")));
        Check(Read(g2) == "one" && Read(g2, "sub/c") == "gamma", "current data survives parent expiry");
        store.TakeTimings();
        collector.CollectGarbage(new() { CurrentOnly = true });
        Check(store.GetRevision(g2).HistoryTruncated && Read(g2) == "one" && Read(g2, "sub/c") == "gamma",
            "revalidate truncated tip before touching removed ancestors");
        ExpectPhases(1, 2);
        Console.WriteLine("PASS Read index reuse, concurrent publication, eviction, corruption and retention");
    }

    private static void CheckCorruption(SnapshotStore store, GenerationId tip, GenerationId parent)
    {
        foreach (var id in new[] { tip, parent })
        {
            // Populate the full-root slot. Replaying a descendant without a read-cache proof must still
            // verify the actual stored ancestor, even after a replacement with a self-consistent checksum.
            if (id == parent) store.OpenRead(parent, "a").Dispose();
            string file = Path.Combine(store.Root, "generations", id.Value, "manifest.bin");
            var original = File.ReadAllBytes(file);
            var stamp = File.GetLastWriteTimeUtc(file);
            var flags = File.GetAttributes(file);
            File.SetAttributes(file, flags & ~FileAttributes.ReadOnly);
            try
            {
                var corrupt = original.ToArray();
                corrupt[^1] ^= 1;
                File.WriteAllBytes(file, corrupt);
                File.SetLastWriteTimeUtc(file, stamp);
                Reject<InvalidDataException>(() => store.OpenRead(tip, "a").Dispose());
                Reject<InvalidDataException>(() => store.Manifest(id));
                Reject<InvalidDataException>(() => store.Fork(id, store.Root + "-invalid"));
                Reject<InvalidDataException>(() => store.VisitFiles(tip, (_, _) => throw new Exception("invalid visitor")));
                if (id != parent) continue;
                // A new but self-consistent digest must trigger full validation of inherited entries.
                using var input = new MemoryStream(original, 38, original.Length - 38);
                using var data = new BrotliStream(input, CompressionMode.Decompress);
                var node = JsonNode.Parse(data)!;
                var directory = node["Updates"]!.AsArray().Select(i => i!["Entry"]!)
                    .Single(e => e["Kind"]!.GetValue<int>() == (int)EntryKind.Directory);
                directory["RelativePath"] = Path.Combine("missing", "other");
                using var payload = new MemoryStream();
                using (var zip = new BrotliStream(payload, CompressionLevel.Fastest, true))
                    System.Text.Json.JsonSerializer.Serialize(zip, node);
                byte[] bytes = payload.ToArray();
                File.WriteAllBytes(file, [.. original[..6], .. SHA256.HashData(bytes), .. bytes]);
                Reject<InvalidDataException>(() => store.Manifest(tip));
                Reject<InvalidDataException>(() => store.OpenRead(tip, "a").Dispose());
            }
            finally
            {
                File.WriteAllBytes(file, original);
                File.SetLastWriteTimeUtc(file, stamp);
                File.SetAttributes(file, flags);
            }
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
