using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>A forked workspace must reuse the shared generation baseline yet still see same-metadata edits.</summary>
internal static class ForkBaselineChecks
{
    public static void Run(string root, bool native)
    {
        string P(string name) => Path.Combine(root, name);
        var source = Directory.CreateDirectory(P("source")).FullName;
        foreach (string name in new[] { "a", "b", "c" }) File.WriteAllText(Path.Combine(source, name), name + name);
        string storeRoot = P("store");
        var store = SnapshotStore.Open(storeRoot);
        var seed = store.Initialize("main", source);
        string xRoot = P("x"), yRoot = P("y");
        var x = store.Fork("main", xRoot);
        var y = store.Fork("main", yRoot);
        try
        {
            // Same length and timestamp: only the journal (native) or a hash can reveal the new bytes.
            string a = Path.Combine(xRoot, "a");
            var stamp = File.GetLastWriteTimeUtc(a);
            File.WriteAllText(a, "AA");
            File.SetLastWriteTimeUtc(a, stamp);
            var preview = x.InspectChanges();
            Check(preview.From == seed && preview.Changes.Count == 1 &&
                preview.Changes[0] is { RelativePath: "a", Before.Sha256: { } old, After.Sha256: { } fresh } && old != fresh,
                "preview reports the same-metadata edit");
            var repeat = x.InspectChanges();
            Check(repeat.From == seed && repeat.Changes.Count == 1 && x.Current == seed, "preview never advances the cursor");
            // The peer is reopened before the first checkpoint of x and keeps the shared baseline.
            y.Dispose();
            y = store.OpenWorkspace(yRoot);
            Check(y.Base == seed && y.Current == seed && y.InspectChanges().Changes.Count == 0, "reopened peer starts clean");
            var first = x.Checkpoint();
            Check(first.ChangedPaths == 1 && x.Diff(seed, first.Id) is [{ RelativePath: "a" }],
                "first checkpoint reports only the edit");
            Same(store, first.Id, xRoot, "first checkpoint matches an independent scan");
            if (native) Check(first.Incremental && first.HashedFiles == 1, "first checkpoint stays journal incremental");
            x.Dispose();
            var reopened = SnapshotStore.Open(storeRoot);
            using (var resumed = reopened.OpenWorkspace(xRoot))
            {
                Check(resumed.Current == first.Id, "reopen resumes the workspace");
                File.WriteAllText(Path.Combine(xRoot, "b"), "BB");
                var second = resumed.Checkpoint();
                Check(second.ChangedPaths == 1 && resumed.Diff(first.Id, second.Id) is [{ RelativePath: "b" }],
                    "reopened checkpoint reports the untouched-file edit");
                Same(reopened, second.Id, xRoot, "reopened checkpoint matches an independent scan");
                if (native) Check(second.Incremental && second.HashedFiles == 1, "reopened checkpoint stays incremental");
            }
            File.WriteAllText(Path.Combine(yRoot, "c"), "CC");
            Check(y.InspectChanges() is { Changes.Count: 1 } && y.Current == seed, "peer preview does not advance");
            var peer = y.Checkpoint();
            Check(peer.ChangedPaths == 1 && y.Diff(seed, peer.Id) is [{ RelativePath: "c" }],
                "peer checkpoint reports its own edit");
            Same(store, peer.Id, yRoot, "peer checkpoint matches an independent scan");
            if (native) Check(peer.Incremental && peer.HashedFiles == 1, "peer checkpoint stays incremental");
        }
        finally { y.Dispose(); x.Dispose(); }
        if (native) CheckRecovery(P("recovery"), source);
    }

    private static void CheckRecovery(string root, string source)
    {
        string db = Path.Combine(root, "db"), work = Path.Combine(root, "work");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);
        var cursor = ReFS.GetUsnCursor(source);
        Check(cursor.MaximumSize != 0, "journal capacity is captured");
        foreach (var stale in new[] { cursor with { MaximumSize = cursor.MaximumSize + 1 },
            new UsnCursor(cursor.VolumeId, cursor.JournalId, cursor.NextUsn) })
        {
            try { ReFS.ReadUsnChanges(source, stale); throw new Exception("Accepted an unprovable journal window"); }
            catch (InvalidDataException) { Check(true, "reject unknown or changed capacity even for in-range cursors"); }
        }
        foreach (string fault in new[] { "damaged", "legacy", "gap", "policy", "resize", "pre-capacity", "budget" })
        {
            store.Fork(seed, work).Dispose();
            string state = Directory.GetFiles(Path.Combine(db, "workspaces"), "*.json").Single();
            var json = JsonNode.Parse(File.ReadAllBytes(state))!;
            string proof = json["ForkSeed"]!.GetValue<string>();
            if (fault == "legacy") json.AsObject().Remove("ForkSeed");
            if (fault == "damaged") json["ForkSeed"] = "!" + proof[1..];
            if (fault == "resize") json["ForkJournalBytes"] = cursor.MaximumSize + 1;
            if (fault == "pre-capacity") json.AsObject().Remove("ForkJournalBytes");
            if (fault == "gap")
            {
                // Move NextUsn to an impossible position without changing the real volume journal.
                byte[] body = Convert.FromBase64String(proof[64..]);
                BitConverter.GetBytes(long.MaxValue).CopyTo(body, body.Length - 3 * 16 - sizeof(long));
                json["ForkSeed"] = Convert.ToHexString(SHA256.HashData(body)) + Convert.ToBase64String(body);
            }
            File.WriteAllText(state, json.ToJsonString());
            var reopened = SnapshotStore.Open(db, new() { PolicyVersion = fault == "policy" ? "2" : "1",
                JournalScanLimit = fault == "budget" ? 1 : 8_000_000 });
            using var ws = reopened.OpenWorkspace(work);
            var file = Path.Combine(work, "a");
            var stamp = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "zz");
            File.SetLastWriteTimeUtc(file, stamp);
            if (fault is "gap" or "resize" or "pre-capacity" or "budget")
                Check(ws.InspectChanges().Overflow, fault + " discontinuity is reported");
            var c = ws.Checkpoint();
            Check(!c.Incremental && c.HashedFiles == 3 && c.ChangedPaths == 1, fault + " binding forces a full scan");
            Same(reopened, c.Id, work, fault + " fallback preserves same-metadata edit");
            ws.Destroy();
        }

        using (var ws = store.Fork(seed, work))
        {
            var first = ws.Checkpoint();
            Check(first.Incremental && first.HashedFiles == 0 && first.ChangedPaths == 0, "clean first checkpoint");
            Check(store.Publish(ws, "main", seed).Published, "publish fork delta before truncation");
        }
        store.CollectGarbage(new() { CurrentOnly = true });
        var cut = SnapshotStore.Open(db);
        using var afterCut = cut.OpenWorkspace(work);
        File.WriteAllText(Path.Combine(work, "c"), "CC");
        var next = afterCut.Checkpoint();
        Check(next.Incremental && next.HashedFiles == 1, "compacted fork retains all target identities");
        Same(cut, next.Id, work, "compacted fork still matches the live tree");
        afterCut.Destroy();
    }

    // Compare ignores FileId and RootHash hashes entries with FileId stripped, so live identities never matter.
    private static void Same(SnapshotStore store, GenerationId id, string work, string label)
    {
        var reference = ReFS.CaptureManifest(work, hashContents: true);
        var manifest = store.Manifest(id);
        Check(manifest.RootHash == reference.RootHash && manifest.Compare(reference).Count == 0, label);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("ForkBaselineChecks: " + name);
        Console.WriteLine("PASS " + name);
    }
}
