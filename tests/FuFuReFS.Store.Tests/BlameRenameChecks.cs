using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>Regressions for <see cref="FileBlameOptions.FollowRenames"/>: verifies explicit LogicalId rename
/// tracking, merge with rename, strict refusal to infer renames from content hashes, and honest HistoryBoundary
/// termination on legacy path-derived entries and truncated history.</summary>
internal static class BlameRenameChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS blame-rename " + label);
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        LinearAndChainedRenames(Path.Combine(root, "linear"));
        NoHashGuessingOnCopyAndRecreate(Path.Combine(root, "no-guess"));
        MergeAcrossRename(Path.Combine(root, "merge"));
        LegacyPathDerivedBoundary(Path.Combine(root, "legacy"));
        TruncatedHistoryBoundary(Path.Combine(root, "truncated"));
    }

    private static void LinearAndChainedRenames(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        Directory.CreateDirectory(Path.Combine(seed, "dir1"));
        File.WriteAllText(Path.Combine(seed, "dir1", "a.txt"), "line1\nline2\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var g1 = store.Initialize("main", seed);

        // g2: edit dir1/a.txt (add line3)
        GenerationId g2, g3, g4, g5;
        using (var cs = store.BeginChanges("main", g1))
        {
            cs.Write("dir1/a.txt", "line1\nline2\nline3\n"u8);
            var r = cs.Commit();
            Check(r.Published, "g2 published");
            g2 = r.Head;
        }
        // g3: move directory dir1 -> dir2
        using (var cs = store.BeginChanges("main", g2))
        {
            cs.Move("dir1", "dir2");
            var r = cs.Commit();
            Check(r.Published, "g3 dir rename published");
            g3 = r.Head;
        }
        // g4: rename file dir2/a.txt -> dir2/b.txt
        using (var cs = store.BeginChanges("main", g3))
        {
            cs.Move("dir2/a.txt", "dir2/b.txt");
            var r = cs.Commit();
            Check(r.Published, "g4 file rename published");
            g4 = r.Head;
        }
        // g5: edit dir2/b.txt (add line4)
        using (var cs = store.BeginChanges("main", g4))
        {
            cs.Write("dir2/b.txt", "line1\nline2\nline3\nline4\n"u8);
            var r = cs.Commit();
            Check(r.Published, "g5 edit after rename published");
            g5 = r.Head;
        }

        // Default FollowRenames=false stays path-scoped (stops at g4 where dir2/b.txt appeared)
        var defaultBlame = store.GetFileBlame("main", "dir2/b.txt");
        Check(defaultBlame.Complete && defaultBlame.Lines.Count == 4 &&
            defaultBlame.Lines[0].Generation == g4 && defaultBlame.Lines[0].OriginPath is null &&
            defaultBlame.Lines[3].Generation == g5,
            "default FollowRenames=false preserves path-only attribution");

        // FollowRenames=true follows LogicalId across file rename + directory rename back to g1 & g2
        var followed = store.GetFileBlame("main", "dir2/b.txt", new() { FollowRenames = true });
        string p1 = Path.Combine("dir1", "a.txt");
        string p5 = Path.Combine("dir2", "b.txt");
        Check(followed.Status == BlameStatus.Ok && followed.Complete && followed.Lines.Count == 4 &&
            followed.Lines[0] is { Generation: var l0, Origin: BlameOrigin.Proven, OriginPath: var op0 } && l0 == g1 && op0 == p1 &&
            followed.Lines[1] is { Generation: var l1, Origin: BlameOrigin.Proven, OriginPath: var op1 } && l1 == g1 && op1 == p1 &&
            followed.Lines[2] is { Generation: var l2, Origin: BlameOrigin.Proven, OriginPath: var op2 } && l2 == g2 && op2 == p1 &&
            followed.Lines[3] is { Generation: var l3, Origin: BlameOrigin.Proven, OriginPath: var op3 } && l3 == g5 && op3 == p5,
            "FollowRenames=true traces lines across chained file and directory renames");
    }

    private static void NoHashGuessingOnCopyAndRecreate(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "orig.txt"), "alpha\nbeta\n");
        File.WriteAllText(Path.Combine(seed, "victim.txt"), "old-victim\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var g1 = store.Initialize("main", seed);

        // Copy creates a fresh LogicalId with identical SHA-256 bytes
        GenerationId g2, g3, g4;
        using (var cs = store.BeginChanges("main", g1))
        {
            cs.Copy("orig.txt", "copied.txt");
            var r = cs.Commit();
            Check(r.Published, "copy commit published");
            g2 = r.Head;
        }
        var copyBlame = store.GetFileBlame(g2, "copied.txt", new() { FollowRenames = true });
        Check(copyBlame.Complete && copyBlame.Lines.Count == 2 &&
            copyBlame.Lines.All(l => l.Generation == g2 && l.Origin == BlameOrigin.Proven && l.OriginPath == "copied.txt"),
            "FollowRenames never guesses rename from identical content on Copy");

        // Delete orig.txt + Write recreated.txt with identical bytes -> fresh LogicalId -> must NOT trace to g1
        using (var cs = store.BeginChanges("main", g2))
        {
            cs.Delete("orig.txt");
            cs.Write("recreated.txt", "alpha\nbeta\n"u8);
            var r = cs.Commit();
            Check(r.Published, "delete+recreate published");
            g3 = r.Head;
        }
        var recreateBlame = store.GetFileBlame(g3, "recreated.txt", new() { FollowRenames = true });
        Check(recreateBlame.Complete && recreateBlame.Lines.Count == 2 &&
            recreateBlame.Lines.All(l => l.Generation == g3 && l.Origin == BlameOrigin.Proven),
            "FollowRenames never guesses rename from identical SHA-256 on delete+recreate");

        // Delete victim.txt + Move copied.txt -> victim.txt in same commit: victim.txt now has copied.txt's LogicalId!
        using (var cs = store.BeginChanges("main", g3))
        {
            cs.Delete("victim.txt");
            cs.Move("copied.txt", "victim.txt");
            var r = cs.Commit();
            Check(r.Published, "replace via move published");
            g4 = r.Head;
        }
        var replacedBlame = store.GetFileBlame(g4, "victim.txt", new() { FollowRenames = true });
        Check(replacedBlame.Complete && replacedBlame.Lines.Count == 2 &&
            replacedBlame.Lines.All(l => l.Generation == g2 && l.Origin == BlameOrigin.Proven && l.OriginPath == "copied.txt"),
            "FollowRenames follows moved LogicalId instead of overwritten path");
    }

    private static void MergeAcrossRename(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "doc.txt"), "base-line\nmiddle\ntail\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var g1 = store.Initialize("main", seed);
        store.CreateBranch("feat", g1);

        // main edits top of doc.txt
        GenerationId mainEdit;
        using (var cs = store.BeginChanges("main", g1))
        {
            cs.Write("doc.txt", "main-top\nbase-line\nmiddle\ntail\n"u8);
            mainEdit = cs.Commit().Head;
        }
        // feat renames doc.txt -> renamed.txt and edits bottom
        GenerationId featRename, featEdit;
        using (var cs = store.BeginChanges("feat", g1))
        {
            cs.Move("doc.txt", "renamed.txt");
            featRename = cs.Commit().Head;
        }
        using (var cs = store.BeginChanges("feat", featRename))
        {
            cs.Write("renamed.txt", "base-line\nmiddle\ntail\nfeat-bottom\n"u8);
            featEdit = cs.Commit().Head;
        }
        var merged = store.MergeBranches("feat", "main", mainEdit, MergeRules.AutoText);
        Check(merged.Published, "merge with rename succeeded");

        var blame = store.GetFileBlame("main", "renamed.txt", new() { FollowRenames = true });
        Check(blame.Complete && blame.Lines.Count == 5 &&
            blame.Lines[0] is { Text: "main-top", Generation: var gm, OriginPath: "doc.txt" } && gm == mainEdit &&
            blame.Lines[1] is { Text: "base-line", Generation: var gb, OriginPath: "doc.txt" } && gb == g1 &&
            blame.Lines[4] is { Text: "feat-bottom", Generation: var gf, OriginPath: "renamed.txt", MergeParent: var mp } &&
            gf == featEdit && mp == featEdit,
            "FollowRenames attributes lines across a merge where one branch renamed the file");
    }

    private static void LegacyPathDerivedBoundary(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "legacy.txt"), "from-legacy\n");
        string storeDir = Path.Combine(root, "store");
        var store = SnapshotStore.Open(storeDir);
        var g1 = store.Initialize("main", seed);

        // Rewrite g1's manifest removing LogicalId (simulating an older v2 manifest whose identity is path-derived)
        StripLogicalIds(storeDir, g1);
        store = SnapshotStore.Open(storeDir);

        // g2: create a new file while g1 contains legacy path-derived entries (cannot prove whether renamed from legacy!)
        GenerationId g2;
        using (var cs = store.BeginChanges("main", g1))
        {
            cs.Write("brandnew.txt", "from-legacy\n"u8);
            var r = cs.Commit();
            Check(r.Published, "g2 over legacy g1 published");
            g2 = r.Head;
        }
        var blameNew = store.GetFileBlame(g2, "brandnew.txt", new() { FollowRenames = true });
        Check(blameNew.Status == BlameStatus.Ok && !blameNew.Complete &&
            blameNew.Lines.All(l => l.Origin == BlameOrigin.HistoryBoundary && l.Generation == g2),
            "FollowRenames stops with HistoryBoundary when parent has legacy path-derived entries");

        // Also check Move of legacy entry: ChangePlan assigns legacy path-derived GUID as LogicalId;
        // parent still lacks explicit LogicalId -> stops honestly at HistoryBoundary!
        GenerationId g3;
        using (var cs = store.BeginChanges("main", g2))
        {
            cs.Move("legacy.txt", "moved-legacy.txt");
            var r = cs.Commit();
            Check(r.Published, "g3 move of legacy entry published");
            g3 = r.Head;
        }
        var blameMoved = store.GetFileBlame(g3, "moved-legacy.txt", new() { FollowRenames = true });
        Check(blameMoved.Status == BlameStatus.Ok && !blameMoved.Complete &&
            blameMoved.Lines.All(l => l.Origin == BlameOrigin.HistoryBoundary),
            "FollowRenames stops with HistoryBoundary on path-derived legacy identity");
    }

    private static void TruncatedHistoryBoundary(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "a.txt"), "line1\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), new StoreOptions { CompactEvery = 2 });
        var g1 = store.Initialize("main", seed);
        GenerationId g2, g3;
        using (var cs = store.BeginChanges("main", g1))
        {
            cs.Move("a.txt", "b.txt");
            g2 = cs.Commit().Head;
        }
        using (var cs = store.BeginChanges("main", g2))
        {
            cs.Write("b.txt", "line1\nline2\n"u8);
            g3 = cs.Commit().Head;
        }
        store.CollectGarbage(new GcOptions { CurrentOnly = true });
        var blame = store.GetFileBlame("main", "b.txt", new() { FollowRenames = true });
        Check(blame.Status == BlameStatus.Ok && !blame.Complete && blame.Stop == HistoryStop.Truncated &&
            blame.Lines.All(l => l.Origin == BlameOrigin.HistoryBoundary && l.Generation == g3),
            "FollowRenames respects HistoryTruncated boundary honestly");
    }

    private static void StripLogicalIds(string storeDir, GenerationId id)
    {
        string manifestPath = Path.Combine(storeDir, "generations", id.Value, "manifest.bin");
        byte[] raw = File.ReadAllBytes(manifestPath);
        byte[] header = raw[..6];
        string json;
        using (var input = new MemoryStream(raw, 38, raw.Length - 38))
        using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
        using (var reader = new StreamReader(brotli, Encoding.UTF8))
            json = reader.ReadToEnd();
        var node = JsonNode.Parse(json)!.AsObject();
        foreach (var item in node["Updates"]!.AsArray())
            item!.AsObject().Remove("LogicalId");
        using var body = new MemoryStream();
        using (var brotli = new BrotliStream(body, CompressionLevel.Fastest, leaveOpen: true))
            brotli.Write(Encoding.UTF8.GetBytes(node.ToJsonString()));
        byte[] compressed = body.ToArray();
        byte[] digest = SHA256.HashData(compressed);
        File.SetAttributes(manifestPath, FileAttributes.Normal);
        using (var outFile = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            outFile.Write(header);
            outFile.Write(digest);
            outFile.Write(compressed);
        }
        File.SetAttributes(manifestPath, FileAttributes.ReadOnly);
    }
}
