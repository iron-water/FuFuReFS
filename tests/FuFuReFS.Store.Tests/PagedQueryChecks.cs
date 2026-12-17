using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

// Verifies LogicalWorkspace query wiring (Snapshot, ListDirectory, ListDirectoryPage, Glob, GlobPage,
// ReadBytes, ReadLines), sparse ChangePlan commits, exact TreeHash parity across full & incremental
// builds, zero LoadIndex calls on indexed reopened stores, and binary v3 tamper fallback.
internal static class PagedQueryChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("PagedQueryChecks: " + label);
        Console.WriteLine("PASS paged queries: " + label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS paged queries: " + label); return; }
        throw new InvalidOperationException("PagedQueryChecks: expected " + typeof(T).Name + " for " + label);
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        // 1,200 files (> BinaryPageThreshold 1024) exercises format v3 compact binary pages automatically.
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        for (int d = 0; d < 12; d++)
        {
            string dir = Path.Combine(source, $"d{d:D2}");
            Directory.CreateDirectory(dir);
            for (int f = 0; f < 100; f++)
            {
                string ext = (f % 5 == 0) ? ".md" : ".txt";
                File.WriteAllText(Path.Combine(dir, $"f{f:D3}{ext}"), $"dir={d:D2}\nfile={f:D3}\nline3\n");
            }
        }
        Directory.CreateDirectory(Path.Combine(source, "d05", "nested"));
        File.WriteAllText(Path.Combine(source, "d05", "nested", "deep.txt"), "\uFEFFalpha\r\nbeta\ngamma\n");
        Directory.CreateDirectory(Path.Combine(source, "empty_dir"));
        File.WriteAllText(Path.Combine(source, "root.txt"), "top-level\nsecond\n");

        bool hasLink = false;
        try
        {
            File.CreateSymbolicLink(Path.Combine(source, "alias.txt"), "root.txt");
            hasLink = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }

        string storePath = Path.Combine(root, "store");
        var buildStore = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true });
        var gen0 = buildStore.Initialize("main", source);
        var manifest0 = buildStore.Manifest(gen0);
        var fullReport = buildStore.BuildPageIndex(gen0);
        Check(!fullReport.Incremental && fullReport.Pages >= 5, "binary page index built for 1200+ entries");

        // Confirm on-disk binary magic FFPG\x03 and FFPL\x03.
        string pageArea = Path.Combine(storePath, "locks", "pages-v1");
        byte[] rootRaw = File.ReadAllBytes(Path.Combine(pageArea, gen0.Value + ".root"));
        Check(rootRaw.Length > 37 && rootRaw.AsSpan(32, 5).SequenceEqual("FFPG\x03"u8), "large tree uses compact binary root magic");
        string firstLeaf = Directory.EnumerateFiles(pageArea, "*.leaf").First();
        Check(File.ReadAllBytes(firstLeaf).AsSpan(0, 5).SequenceEqual("FFPL\x03"u8), "large tree uses compact binary leaf magic");

        // Reopen with CollectTimings = true so we can prove zero LoadIndex calls on all paged operations!
        var timedOptions = new StoreOptions { UsePageIndex = true, CollectTimings = true };
        void AssertNoFullLoad(SnapshotStore s, string label)
        {
            var timings = s.TakeTimings();
            long loads = timings.FirstOrDefault(p => p.Phase == StorePhase.LoadIndex)?.Calls ?? 0;
            Check(loads == 0, label + " triggered 0 LoadIndex calls (actual=" + loads + ")");
        }

        // 1. All LogicalWorkspace query paths on reopened binary-indexed store.
        var readerStore = SnapshotStore.Open(storePath, timedOptions);
        using (var ws = readerStore.OpenLogicalWorkspace("main"))
        {
            var snap = ws.Snapshot();
            Check(snap.Stamp == manifest0.RootHash && snap.Generation == gen0 && snap.Source == WorkspaceQuerySource.Logical,
                "Snapshot returns exact manifest RootHash from binary page root");

            var st = ws.Stat("d05/nested/deep.txt");
            Check(st != null && st.Kind == EntryKind.File, "Stat resolves file from binary leaf");

            var bytes = ws.ReadBytes("d05/nested/deep.txt", 3, 5);
            Check(Encoding.UTF8.GetString(bytes.Data) == "alpha" && bytes.Snapshot == snap && !bytes.AtEnd,
                "ReadBytes serves range with exact snapshot");
            var zeroRead = ws.ReadBytes("d05/nested/deep.txt", 0, 0);
            Check(zeroRead.Data.Length == 0 && !zeroRead.AtEnd && zeroRead.Snapshot == snap, "ReadBytes count=0 succeeds");
            var pastEndRead = ws.ReadBytes("d05/nested/deep.txt", bytes.TotalLength, 10);
            Check(pastEndRead.Data.Length == 0 && pastEndRead.AtEnd, "ReadBytes at EOF returns empty AtEnd");
            Throws<FileNotFoundException>(() => ws.ReadBytes("d05/missing.txt"), "ReadBytes missing file");
            Throws<FileNotFoundException>(() => ws.ReadBytes("d05"), "ReadBytes directory rejected");
            if (hasLink)
            {
                Throws<InvalidOperationException>(() => ws.ReadBytes("alias.txt"), "ReadBytes refuses link");
                Throws<InvalidOperationException>(() => ws.ReadLines("alias.txt"), "ReadLines refuses link");
            }

            var linePage1 = ws.ReadLines("d05/nested/deep.txt", 1, 2, 4096);
            Check(linePage1.Lines.Select(l => l.Text).SequenceEqual(["alpha", "beta"]) && linePage1.Next != null && linePage1.Snapshot == snap,
                "ReadLines page 1 serves decoded lines with exact snapshot");
            var linePage2 = ws.ReadLines(linePage1.Next!);
            Check(linePage2.Lines.Select(l => l.Text).SequenceEqual(["gamma"]) && linePage2.Next == null && linePage2.Snapshot == snap,
                "ReadLines page 2 continues cursor seamlessly");

            var dirAll = ws.ListDirectory("d03");
            var expectedD03 = manifest0.Entries.Where(e => Path.GetDirectoryName(e.RelativePath) == "d03")
                .Select(e => e.RelativePath).ToArray();
            Check(dirAll.Select(e => e.RelativePath).SequenceEqual(expectedD03), "ListDirectory matches Manifest in ordinal order");
            Check(ws.ListDirectory("empty_dir").Count == 0, "ListDirectory handles empty directory");
            Throws<DirectoryNotFoundException>(() => ws.ListDirectory("no_such_dir"), "ListDirectory missing dir throws");
            Throws<DirectoryNotFoundException>(() => ws.ListDirectory("root.txt"), "ListDirectory file throws");

            var dp1 = ws.ListDirectoryPage("d03", 40);
            Check(dp1.TotalEntries == 100 && dp1.Entries.Count == 40 && dp1.Next != null && dp1.Snapshot == snap,
                "ListDirectoryPage returns exact TotalEntries and page 1");
            var walked = new List<string>(dp1.Entries.Select(e => e.RelativePath));
            var cur = dp1.Next;
            while (cur != null)
            {
                var next = ws.ListDirectoryPage(cur);
                walked.AddRange(next.Entries.Select(e => e.RelativePath));
                cur = next.Next;
            }
            Check(walked.SequenceEqual(expectedD03), "ListDirectoryPage continuation covers directory completely");

            var scopedGlob = ws.Glob("d05/**/*.txt");
            var expectedScoped = manifest0.Entries
                .Where(e => e.Kind == EntryKind.File &&
                    (e.RelativePath.StartsWith("d05" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) &&
                    e.RelativePath.EndsWith(".txt", StringComparison.Ordinal))
                .Select(e => e.RelativePath).ToArray();
            Check(scopedGlob.Select(e => e.RelativePath).SequenceEqual(expectedScoped), "prefix-scoped Glob matches Manifest");

            var directGlob = ws.Glob("d05/*.md");
            var expectedDirect = manifest0.Entries
                .Where(e => e.Kind == EntryKind.File && Path.GetDirectoryName(e.RelativePath) == "d05" &&
                    e.RelativePath.EndsWith(".md", StringComparison.Ordinal))
                .Select(e => e.RelativePath).ToArray();
            Check(directGlob.Select(e => e.RelativePath).SequenceEqual(expectedDirect), "direct-children Glob matches Manifest");

            var gpReq = new WorkspaceGlobRequest
            {
                Include = ["d05/**"],
                Exclude = ["d05/nested/**"],
                Files = true,
                Directories = true,
                PageSize = 30
            };
            var gp1 = ws.GlobPage(gpReq);
            Check(gp1.TotalMatches == 101 && gp1.Entries.Count == 30 && gp1.Next != null && gp1.Snapshot == snap,
                "GlobPage scoped with exclude and directories returns exact count");
            var gWalked = new List<string>(gp1.Entries.Select(e => e.RelativePath));
            var gCur = gp1.Next;
            while (gCur != null)
            {
                var next = ws.GlobPage(gCur);
                gWalked.AddRange(next.Entries.Select(e => e.RelativePath));
                gCur = next.Next;
            }
            Check(gWalked.Count == 101 && gWalked[0] == "d05", "GlobPage continuation covers all matches in ordinal order");

            var wildGlob = ws.GlobPage(new WorkspaceGlobRequest { Include = ["**/*.md"], PageSize = 50 });
            Check(wildGlob.TotalMatches == 240 && wildGlob.Entries.Count == 50 && wildGlob.Next != null,
                "wildcard GlobPage streams leaves without LoadIndex");
        }
        AssertNoFullLoad(readerStore, "all reopened paged LogicalWorkspace queries");

        // 2. Sparse CreateLogicalWorkspace + sparse ChangeSet commit without LoadIndex!
        var writerStore = SnapshotStore.Open(storePath, timedOptions);
        GenerationId gen1;
        using (var branchWs = writerStore.CreateLogicalWorkspace("lane", gen0))
        {
            using var batch = branchWs.BeginChanges();
            batch.Write("d02/f010.md", "edited-in-sparse\n"u8);
            batch.Write("d02/new_sparse.txt", "brand-new\n"u8);
            batch.CreateDirectory("d02/sub_sparse");
            batch.Write("d02/sub_sparse/inside.txt", "nested-new\n"u8);
            batch.Move("d04/f001.txt", "d04/f001_renamed.txt");
            batch.Copy("d04/f002.txt", "d04/f002_copied.txt");
            batch.Delete("d04/f003.txt");
            var res = batch.Commit();
            Check(res.Published, "sparse ChangeSet committed on reopened store");
            gen1 = res.Head;
        }
        AssertNoFullLoad(writerStore, "CreateLogicalWorkspace + sparse ChangeSet commit");

        // Verify sparse commit matches authoritative v2 replay & incremental BuildPageIndex produces exact TreeHash!
        var verifyStore = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = false });
        var manifest1 = verifyStore.Manifest(gen1);
        Check(manifest1.GetEntry("d02/new_sparse.txt") != null &&
              manifest1.GetEntry("d02/sub_sparse/inside.txt") != null &&
              manifest1.GetEntry("d04/f001.txt") == null &&
              manifest1.GetEntry("d04/f001_renamed.txt") != null &&
              manifest1.GetEntry("d04/f002_copied.txt") != null &&
              manifest1.GetEntry("d04/f003.txt") == null,
              "sparse commit manifest matches every added, moved, copied and deleted path");

        var incReport = buildStore.BuildPageIndex(gen1);
        Check(incReport.Incremental && incReport.SharedPages > 0 && incReport.RewrittenPages < incReport.Pages,
            "incremental binary BuildPageIndex reuses untouched leaves after sparse commit");

        var reopened1 = SnapshotStore.Open(storePath, timedOptions);
        using (var ws1 = reopened1.OpenLogicalWorkspace("lane"))
        {
            var snap1 = ws1.Snapshot();
            Check(snap1.Stamp == manifest1.RootHash, "incremental binary BuildPageIndex preserves bit-exact TreeManifest.RootHash");
            Check(Encoding.UTF8.GetString(ws1.ReadBytes("d02/f010.md").Data) == "edited-in-sparse\n" &&
                  Encoding.UTF8.GetString(ws1.ReadBytes("d02/sub_sparse/inside.txt").Data) == "nested-new\n" &&
                  ws1.Stat("d04/f003.txt") == null &&
                  ws1.Stat("d04/f001_renamed.txt") != null,
                  "reopened queries serve incrementally updated binary pages");
        }
        AssertNoFullLoad(reopened1, "reopened queries after incremental binary BuildPageIndex");

        // 3. Stale cursor rejection across generations on paged path.
        using (var wsStale = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true }).OpenLogicalWorkspace("lane"))
        {
            var oldPage = wsStale.ListDirectoryPage("d03", 10);
            var oldLines = wsStale.ReadLines("d05/nested/deep.txt", 1, 1, 4096);
            using (var b = wsStale.BeginChanges())
            {
                b.Write("d03/f001.txt", "mutated\n"u8);
                Check(b.Commit().Published, "advance branch for stale cursor test");
            }
            var gen2 = wsStale.Head;
            buildStore.BuildPageIndex(gen2);
            Throws<InvalidOperationException>(() => wsStale.ListDirectoryPage(oldPage.Next!), "stale paged directory cursor rejected");
            Throws<InvalidOperationException>(() => wsStale.ReadLines(oldLines.Next!), "stale paged line cursor rejected");
        }

        // 4. Sparse ChangePlan fallback cases (directory delete & quota limit & path past last fence).
        using (var wsFallback = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true }).OpenLogicalWorkspace("main"))
        {
            using var b = wsFallback.BeginChanges();
            b.Delete("d05", recursive: true);
            b.Write("zzz_after_last_fence.txt", "tail\n"u8);
            var r = b.Commit();
            Check(r.Published && wsFallback.Stat("d05") == null && wsFallback.Stat("zzz_after_last_fence.txt") != null,
                "sparse ChangePlan safely falls back on recursive directory delete and tail paths");
        }
        {
            var quotaStore = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true, MaxFiles = (int)manifest0.FileCount });
            using var b = quotaStore.BeginChanges("main", quotaStore.Head("main"));
            // Adding a new file after deleting d05 won't overflow, so test on gen0 directly with a branch at gen0.
            quotaStore.CreateBranch("quota-b", gen0);
            using var bq = quotaStore.BeginChanges("quota-b", gen0);
            bq.Write("d01/overflow.txt", "x"u8);
            Throws<NotSupportedException>(() => bq.Commit(), "sparse ChangePlan enforces MaxFiles quota");
        }

        // 5. Binary v3 tamper & corruption fallback tests on a branch pinned at gen1.
        buildStore.CreateBranch("tamper-lane", gen1);
        var pristine = Directory.EnumerateFiles(pageArea).ToDictionary(f => Path.GetFileName(f)!, File.ReadAllBytes);
        void Restore()
        {
            foreach (string f in Directory.EnumerateFiles(pageArea).ToArray()) File.Delete(f);
            foreach (var (name, data) in pristine) File.WriteAllBytes(Path.Combine(pageArea, name), data);
        }
        void AssertFallback(string label)
        {
            var s = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true });
            using var w = s.OpenLogicalWorkspace("tamper-lane");
            Check(w.Snapshot().Stamp == manifest1.RootHash &&
                  Encoding.UTF8.GetString(w.ReadBytes("d02/f010.md").Data) == "edited-in-sparse\n" &&
                  w.ListDirectoryPage("d03", 10).TotalEntries == 100 &&
                  w.Glob("d05/*.md").Count == 20,
                  "binary tamper falls back to v2 (" + label + ")");
        }

        string rootFile1 = Path.Combine(pageArea, gen1.Value + ".root");
        byte[] goodRoot1 = File.ReadAllBytes(rootFile1);
        // Flipped byte in root body
        File.WriteAllBytes(rootFile1, [.. goodRoot1[..^1], (byte)(goodRoot1[^1] ^ 0xFF)]);
        AssertFallback("flipped byte in binary root");
        // Truncated root body with recomputed valid checksum
        byte[] truncBody = goodRoot1[32..(goodRoot1.Length - 10)];
        File.WriteAllBytes(rootFile1, [.. SHA256.HashData(truncBody), .. truncBody]);
        AssertFallback("truncated binary root with matching checksum");
        // Trailing garbage byte with recomputed valid checksum
        byte[] extraBody = [.. goodRoot1[32..], 0x42];
        File.WriteAllBytes(rootFile1, [.. SHA256.HashData(extraBody), .. extraBody]);
        AssertFallback("trailing garbage in binary root");
        // Wrong magic with recomputed valid checksum
        byte[] badMagic = (byte[])goodRoot1[32..].Clone();
        badMagic[4] = 0x7F;
        File.WriteAllBytes(rootFile1, [.. SHA256.HashData(badMagic), .. badMagic]);
        AssertFallback("bad magic in binary root");
        Restore();

        // Corrupt all leaves (truncated + garbage)
        foreach (string leaf in Directory.EnumerateFiles(pageArea, "*.leaf")) File.WriteAllBytes(leaf, "FFPL\x03\x01\x00"u8.ToArray());
        AssertFallback("corrupt binary leaves");
        Restore();

        // Corrupt all .dirs files
        foreach (string dirs in Directory.EnumerateFiles(pageArea, "*.dirs")) File.WriteAllBytes(dirs, "FFPD\x03"u8.ToArray());
        AssertFallback("corrupt .dirs sidecar");
        Restore();

        // Damaged leaf during sparse ChangeSet commit falls back cleanly to v2!
        foreach (string leaf in Directory.EnumerateFiles(pageArea, "*.leaf")) File.WriteAllBytes(leaf, [0x00]);
        var sparseFallbackStore = SnapshotStore.Open(storePath, new StoreOptions { UsePageIndex = true });
        using (var b = sparseFallbackStore.BeginChanges("tamper-lane", gen1))
        {
            b.Write("d02/f010.md", "after-corrupt-leaf\n"u8);
            var res = b.Commit();
            Check(res.Published && Encoding.UTF8.GetString(
                SnapshotStore.Open(storePath).OpenLogicalWorkspace("tamper-lane").ReadBytes("d02/f010.md").Data) == "after-corrupt-leaf\n",
                "sparse ChangePlan falls back cleanly when binary leaves are corrupted");
        }
        Restore();

        Console.WriteLine("PASS PagedQueryChecks: logical queries, sparse ChangePlan, exact RootHash and binary v3 integrity");
    }
}
