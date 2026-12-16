using FuFuReFS;
using FuFuReFS.Store;

internal static class MoveChecks
{
    public static void Run(string root, bool refs)
    {
        string P(string name) => Path.Combine(root, "live", name);
        Directory.CreateDirectory(P("old/sub"));
        Directory.CreateDirectory(P("other"));
        File.WriteAllText(P("old/sub/unchanged"), new string('a', 8192));
        File.WriteAllText(P("old/sub/changed"), "old");
        var stamp = File.GetLastWriteTimeUtc(P("old/sub/changed"));
        var s = SnapshotStore.Open(Path.Combine(root, "store"), new()
        {
            Policy = name => name == "hidden" ? EntryPolicy.Exclude : name == "obj" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track,
            CompactEvery = 4
        });
        var initial = s.Initialize("main", P(""));
        using var w = s.Attach("main", P(""));
        Checkpoint Take(string label)
        {
            var c = w.Checkpoint();
            if (refs && !c.Incremental) throw new Exception(label + " fell back: " + c.FallbackReason);
            Console.WriteLine($"PASS {label} incremental={c.Incremental} hashed={c.HashedFiles} reused={c.ReusedHashes} directories={c.ScannedDirectories}");
            return c;
        }
        Directory.Move(P("old"), P("other/moved"));
        Directory.CreateDirectory(P("old"));
        File.WriteAllText(P("old/new"), "new");
        File.WriteAllText(P("other/moved/sub/changed"), "now");
        File.SetLastWriteTimeUtc(P("other/moved/sub/changed"), stamp);
        var c = Take("move with same-name replacement and identical-metadata child write");
        if (refs && (c.ReusedHashes < 1 || c.HashedFiles != 2)) throw new Exception("Did not isolate dirty children.");
        if (refs)
        {
            foreach (var child in new[] { "", "/sub", "/sub/changed", "/sub/unchanged" })
                if (s.GetLogicalId(initial, "old" + child) is not Guid original ||
                    s.GetLogicalId(c.Id, "other/moved" + child) != original || s.GetLogicalId(c.Id, "old" + child) == original)
                    throw new Exception("Lost or duplicated logical identity under moved directory: " + child);
            Console.WriteLine("PASS journal-backed directory move preserves child identities through edits and replacement");
        }
        using (var r = new StreamReader(s.OpenRead(c.Id, Path.Combine("other", "moved", "sub", "changed"))))
            if (r.ReadToEnd() != "now") throw new Exception("Missed dirty moved child.");
        Directory.Move(P("other/moved"), P("temp"));
        Directory.Move(P("temp"), P("other/MOVED"));
        var upper = Take("case-only directory rename");
        string rel = Path.Combine("other", "MOVED", "sub", "unchanged");
        if (s.Manifest(upper.Id).GetEntry(rel)?.RelativePath != rel || refs && upper.HashedFiles != 0) throw new Exception("Incorrect path spelling or hash reuse.");
        using (var f = s.Fork(upper.Id, Path.Combine(root, "fork")))
        {
            if (File.ReadAllText(Path.Combine(f.Root, rel)) != new string('a', 8192)) throw new Exception("Wrong owner path on fork.");
            f.Destroy();
        }
        Directory.Move(P("other/MOVED"), P("obj"));
        var snapshot = Take("move into SnapshotOnly");
        if (s.Manifest(snapshot.Id).GetEntry(Path.Combine("obj", "sub", "unchanged"))?.SnapshotOnly != true) throw new Exception("Policy not updated.");
        Directory.Move(P("obj"), P("hidden"));
        var hidden = Take("move into excluded tree");
        if (s.Manifest(hidden.Id).FileCount != 1) throw new Exception("Excluded subtree leaked.");
        Directory.Move(P("hidden"), Path.Combine(root, "outside"));
        Directory.Move(Path.Combine(root, "outside"), P("returned"));
        if (s.Manifest(Take("subtree moved into root").Id).FileCount != 3) throw new Exception("Missing returned subtree.");
        Directory.Move(P("returned"), Path.Combine(root, "outside"));
        File.WriteAllText(P("returned"), "file");
        if (s.Manifest(Take("directory replaced by file").Id).FileCount != 2) throw new Exception("Stale descendants.");
        File.WriteAllText(P("old/new"), "NEW");
        File.SetLastWriteTimeUtc(P("old/new"), stamp);
        Directory.CreateDirectory(P("old/newdir"));
        var last = Take("rescan dirty siblings of new directory");
        using var final = new StreamReader(s.OpenRead(last.Id, Path.Combine("old", "new")));
        if (final.ReadToEnd() != "NEW") throw new Exception("Lost dirty sibling.");
        if (refs) CheckSharedOwner(root);
    }

    private static void CheckSharedOwner(string root)
    {
        var tree = Directory.CreateDirectory(Path.Combine(root, "shared-source")).FullName;
        var block = Path.Combine(tree, "block");
        var bytes = new byte[checked((int)ReFS.Probe(tree).ClusterBytes + 7)];
        bytes[^1] = 42;
        File.WriteAllBytes(block, bytes);
        var store = SnapshotStore.Open(Path.Combine(root, "shared-store"), new() { RotateAfter = 8 });
        var owner = store.Initialize("shared", tree);
        using var writer = store.Attach("shared", tree);
        File.Move(block, Path.Combine(tree, "moved"));
        File.WriteAllBytes(block, bytes);
        var tip = writer.Checkpoint().Id;
        if (store.GetLogicalId(owner, "block") is not Guid original || store.GetLogicalId(tip, "moved") != original ||
            store.GetLogicalId(tip, "block") == original) throw new Exception("Renamed and recreated files share identity.");
        Console.WriteLine("PASS a renamed file retains its identity while an identical replacement gets a new one");
        using var fork = store.ForkDeferred(tip, Path.Combine(root, "shared-fork"), new() { BatchSize = 1 });
        fork.WaitForReadyAsync().GetAwaiter().GetResult();
        var state = Path.Combine(store.Root, "generations", owner.Value, "rotation", "state.json");
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(state));
        if (json.RootElement.GetProperty("Files").GetProperty("block").GetProperty("Uses").GetInt64() != 2 ||
            !File.ReadAllBytes(Path.Combine(fork.Root, "block")).SequenceEqual(bytes) ||
            !File.ReadAllBytes(Path.Combine(fork.Root, "moved")).SequenceEqual(bytes))
            throw new Exception("Each destination must reserve one clone use of the shared owner.");
        fork.Destroy();
        Console.WriteLine("PASS rotation counts both destinations of a moved and recreated identical file");
    }
}
