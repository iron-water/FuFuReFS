using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>End-to-end structural operations, policy/symlink enforcement, crash recovery, CAS conflict, and
/// v2 publication regressions for <see cref="CompactWorkspace"/>.</summary>
internal static class CompactStructureChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static string ReadString(CompactWorkspace ws, string path)
    {
        using var ms = new MemoryStream();
        ws.CopyTo(path, ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        BasicStructureAndPublish(Path.Combine(root, "basic"));
        PolicyAndLinkRejection(Path.Combine(root, "policy"));
        DraftCorruptionAndPublishConflict(Path.Combine(root, "corrupt"));
    }

    private static void BasicStructureAndPublish(string root)
    {
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "dir"));
        Directory.CreateDirectory(Path.Combine(source, "keep"));
        File.WriteAllText(Path.Combine(source, "root.txt"), "root-v0");
        File.WriteAllText(Path.Combine(source, "dir", "orig.txt"), "orig-v0");
        File.WriteAllText(Path.Combine(source, "dir", "obsolete.txt"), "drop-me");
        byte[] largeBase = new byte[256 * 1024];
        new Random(77).NextBytes(largeBase);
        File.WriteAllBytes(Path.Combine(source, "keep", "big.bin"), largeBase);

        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var basis = store.Initialize("main", source);
        string compactDir = Path.Combine(root, "compact");
        var ws = store.OpenCompactWorkspace("main", basis, compactDir);
        var head = ws.Head();
        Check(head.Operations.Count == 0, "compact initial operations are empty");

        // 1. CreateDirectory & nested WriteBatch
        head = ws.CreateDirectory(head.Revision, "fresh");
        head = ws.CreateDirectory(head.Revision, "fresh/nested");
        Check(Throws<IOException>(() => ws.CreateDirectory(head.Revision, "fresh")), "compact CreateDirectory rejects duplicate");
        Check(Throws<DirectoryNotFoundException>(() => ws.CreateDirectory(head.Revision, "missing/sub")), "compact CreateDirectory requires parent");
        head = ws.WriteBatch(head.Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["fresh/nested/draft.txt"] = "draft-hello"u8.ToArray(),
            ["dir/orig.txt"] = "orig-v1"u8.ToArray(),
            ["dir/added.txt"] = "added-in-dir"u8.ToArray(),
        });
        Check(ReadString(ws, "fresh/nested/draft.txt") == "draft-hello", "compact CopyTo reads file in created directory");

        // 2. Delete non-empty dir fails when recursive=false (even when only draft files are inside)
        Check(Throws<IOException>(() => ws.Delete(head.Revision, "fresh/nested", recursive: false)),
            "compact Delete(recursive=false) rejects directory with draft-only child");
        head = ws.Delete(head.Revision, "dir/obsolete.txt");
        Check(Throws<FileNotFoundException>(() => ws.CopyTo("dir/obsolete.txt", Stream.Null)),
            "compact CopyTo rejects deleted base file");

        // 3. Copy directory (carries both base unmodified and draft edited/added files)
        head = ws.Copy(head.Revision, "dir", "dir-copy");
        Check(ReadString(ws, "dir-copy/orig.txt") == "orig-v1", "compact Copy directory carries draft-edited file");
        Check(ReadString(ws, "dir-copy/added.txt") == "added-in-dir", "compact Copy directory carries draft-added file");
        Check(Throws<FileNotFoundException>(() => ws.CopyTo("dir-copy/obsolete.txt", Stream.Null)),
            "compact Copy directory excludes previously deleted child");

        // 4. Move directory carrying draft + base files, and verify old path is absent
        head = ws.Move(head.Revision, "dir", "dir-moved");
        Check(ReadString(ws, "dir-moved/orig.txt") == "orig-v1", "compact Move directory carries draft-edited file");
        Check(ReadString(ws, "dir-moved/added.txt") == "added-in-dir", "compact Move directory carries draft-added file");
        Check(Throws<FileNotFoundException>(() => ws.CopyTo("dir/orig.txt", Stream.Null)),
            "compact Move removes old directory paths");

        // 5. Move unmodified large base file, then ReplaceRange on its new path
        head = ws.Move(head.Revision, "keep/big.bin", "fresh/big-moved.bin");
        using (var readMoved = new MemoryStream())
        {
            ws.CopyTo("fresh/big-moved.bin", readMoved);
            Check(readMoved.ToArray().SequenceEqual(largeBase), "compact CopyTo reads moved unmodified base file");
        }
        byte[] patch = "PATCHED-4096"u8.ToArray();
        using (var ms = new MemoryStream(patch))
            head = ws.ReplaceRange(head.Revision, "fresh/big-moved.bin", 65536, patch.Length, ms);
        byte[] expectedLarge = (byte[])largeBase.Clone();
        Array.Copy(patch, 0, expectedLarge, 65536, patch.Length);
        using (var readSpliced = new MemoryStream())
        {
            ws.CopyTo("fresh/big-moved.bin", readSpliced);
            Check(readSpliced.ToArray().SequenceEqual(expectedLarge), "compact ReplaceRange works on moved base file");
        }

        // 6. Move & Copy file overwrite semantics + draft-only file delete & move
        head = ws.WriteBatch(head.Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["ephemeral.txt"] = "temp"u8.ToArray(),
            ["draft-only.txt"] = "only-draft"u8.ToArray(),
        });
        head = ws.Delete(head.Revision, "ephemeral.txt");
        head = ws.Move(head.Revision, "draft-only.txt", "draft-moved.txt");
        Check(ReadString(ws, "draft-moved.txt") == "only-draft", "compact Move of draft-only file succeeds");
        Check(Throws<IOException>(() => ws.Copy(head.Revision, "draft-moved.txt", "root.txt", overwrite: false)),
            "compact Copy overwrite=false rejects existing file");
        head = ws.Copy(head.Revision, "draft-moved.txt", "root.txt", overwrite: true);
        Check(ReadString(ws, "root.txt") == "only-draft", "compact Copy overwrite=true replaces base file");
        head = ws.Move(head.Revision, "draft-moved.txt", "dir-copy/orig.txt", overwrite: true);
        Check(ReadString(ws, "dir-copy/orig.txt") == "only-draft", "compact Move overwrite=true replaces file");

        // 7. Recursive delete of directory removes draft files and lets Collect reclaim unreachable packs
        head = ws.CreateDirectory(head.Revision, "temp-sub");
        head = ws.WriteBatch(head.Revision, new Dictionary<string, ReadOnlyMemory<byte>> { ["temp-sub/trash.txt"] = "garbage-pack"u8.ToArray() });
        head = ws.Delete(head.Revision, "temp-sub", recursive: true);
        var (packGc, _) = ws.Collect();
        Check(packGc.RemovedPacks >= 1, "compact Collect reclaims pack orphaned by recursive Delete");

        // 8. Reopen workspace preserves full structural state & operations
        var reopened = store.OpenCompactWorkspace("main", basis, compactDir);
        var reopenedHead = reopened.Head();
        Check(reopenedHead.Revision == head.Revision && reopenedHead.Operations.Count == head.Operations.Count,
            "reopened compact workspace preserves revision and structural operations");
        Check(ReadString(reopened, "dir-moved/orig.txt") == "orig-v1", "reopened CopyTo reads moved draft file");
        Check(ReadString(reopened, "root.txt") == "only-draft", "reopened CopyTo reads overwritten file");

        // 9. Publish to v2 & verify full tree, bytes, and non-replacement of v2 basis owners
        var pub = reopened.Publish(reopenedHead.Revision);
        Check(pub.Published && pub.Head != basis, "compact workspace with structural ops publishes to v2");
        var secondPub = reopened.Publish(reopenedHead.Revision);
        Check(!secondPub.Published && secondPub.Head == pub.Head, "compact repeat publish rejected after branch moves");

        using var lws = store.OpenLogicalWorkspace("main");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("root.txt").Data) == "only-draft", "published v2 has overwritten root.txt");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("dir-moved/orig.txt").Data) == "orig-v1", "published v2 has moved dir/orig.txt");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("dir-moved/added.txt").Data) == "added-in-dir", "published v2 has moved draft child");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("dir-copy/orig.txt").Data) == "only-draft", "published v2 has overwritten dir-copy/orig.txt");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("dir-copy/added.txt").Data) == "added-in-dir", "published v2 has copied draft child");
        Check(Encoding.UTF8.GetString(lws.ReadBytes("fresh/nested/draft.txt").Data) == "draft-hello", "published v2 has file inside created dir");
        Check(lws.ReadBytes("fresh/big-moved.bin", 0, expectedLarge.Length).Data.SequenceEqual(expectedLarge), "published v2 has moved + spliced large file");
        Check(lws.Stat("dir") == null && lws.Stat("temp-sub") == null && lws.Stat("keep/big.bin") == null && lws.Stat("ephemeral.txt") == null,
            "published v2 omits deleted and moved-away paths");
        // Verify original basis generation is 100% intact (v2 immutable owners never replaced)
        using var basisRead = store.OpenRead(basis, "keep/big.bin");
        using var basisCopy = new MemoryStream();
        basisRead.CopyTo(basisCopy);
        Check(basisCopy.ToArray().SequenceEqual(largeBase), "v2 basis generation owner remains untouched after compact publish");
    }

    private static void PolicyAndLinkRejection(string root)
    {
        string source = Path.Combine(root, "source");
        string outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(source, "linked"));
        Directory.CreateDirectory(Path.Combine(source, "snapdir"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "ok");
        File.WriteAllText(Path.Combine(source, "snapdir", "snap.txt"), "snap-only");
        File.WriteAllText(Path.Combine(outside, "ext.txt"), "external");
        string linkPath = Path.Combine(source, "linked", "junc");
        if (OperatingSystem.IsWindows())
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /v:off /c mklink /J \"%FF_LINK%\" \"%FF_TGT%\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.Environment["FF_LINK"] = linkPath;
            psi.Environment["FF_TGT"] = outside;
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            Check(p.ExitCode == 0, "compact test created Windows junction");
        }
        else Directory.CreateSymbolicLink(linkPath, outside);

        var store = SnapshotStore.Open(Path.Combine(root, "store"), new StoreOptions
        {
            PolicyVersion = "p1",
            Policy = p => p.StartsWith("excluded", StringComparison.OrdinalIgnoreCase) ? EntryPolicy.Exclude
                : p.StartsWith("snapdir", StringComparison.OrdinalIgnoreCase) ? EntryPolicy.SnapshotOnly
                : EntryPolicy.Track
        });
        var basis = store.Initialize("main", source);
        var ws = store.OpenCompactWorkspace("main", basis, Path.Combine(root, "compact"));
        var rev = ws.Head().Revision;

        Check(Throws<IOException>(() => ws.CreateDirectory(rev, "excluded")), "compact rejects CreateDirectory on excluded path");
        Check(Throws<IOException>(() => ws.CreateDirectory(rev, "snapdir/sub")), "compact rejects CreateDirectory under snapshot-only dir");
        Check(Throws<IOException>(() => ws.Move(rev, "tracked.txt", "excluded")), "compact rejects Move to excluded destination");
        Check(Throws<IOException>(() => ws.Delete(rev, "snapdir/snap.txt")), "compact rejects Delete of snapshot-only file");
        Check(Throws<IOException>(() => ws.Move(rev, "linked", "linked2")), "compact rejects Move of subtree containing symlink");
        Check(Throws<IOException>(() => ws.Copy(rev, "linked", "linked2")), "compact rejects Copy of subtree containing symlink");
        Check(Throws<IOException>(() => ws.Delete(rev, "linked", recursive: true)), "compact rejects recursive Delete of subtree containing symlink");
        Check(Throws<ArgumentException>(() => ws.CreateDirectory(rev, "../escape")), "compact rejects parent escape in CreateDirectory");
        if (OperatingSystem.IsWindows())
        {
            var r2 = ws.CreateDirectory(rev, "CamelDir");
            Check(Throws<DirectoryNotFoundException>(() => ws.CreateDirectory(r2.Revision, "cameldir/sub")),
                "compact rejects Windows case-mismatched parent directory");
            Check(Throws<IOException>(() => ws.Move(r2.Revision, "TRACKED.TXT", "moved.txt")),
                "compact rejects Windows case-mismatched Move source");
        }
    }

    private static void DraftCorruptionAndPublishConflict(string root)
    {
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var basis = store.Initialize("main", source);
        string compactDir = Path.Combine(root, "compact");
        var ws = store.OpenCompactWorkspace("main", basis, compactDir);
        var h1 = ws.CreateDirectory(ws.Head().Revision, "sub");
        var h2 = ws.Move(h1.Revision, "a.txt", "sub/a.txt");

        // Stale draft CAS token rejected
        Check(Throws<InvalidOperationException>(() => ws.Delete(h1.Revision, "sub", recursive: true)),
            "compact structural op rejects stale draft CAS token");

        // Corrupt Operations payload fails closed with InvalidDataException
        string pointer = Path.Combine(compactDir, "draft");
        byte[] backup = File.ReadAllBytes(pointer);
        try
        {
            byte[] badBody = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Format = "FuFuReFS.Compact/1",
                Store = store.Root,
                Branch = "main",
                Basis = basis,
                Changes = Array.Empty<object>(),
                Operations = new[] { new { Kind = 2, Path = "../escape", Target = "sub/x", Recursive = false, Overwrite = false } }
            });
            byte[] badHash = SHA256.HashData(badBody);
            byte[] combined = new byte[badHash.Length + badBody.Length];
            badHash.CopyTo(combined, 0);
            badBody.CopyTo(combined, 32);
            File.WriteAllBytes(pointer, combined);
            Check(Throws<InvalidDataException>(() => ws.Head()), "compact rejects tampered Operation with non-canonical path");
        }
        finally
        {
            File.WriteAllBytes(pointer, backup);
        }
        Check(ws.Head().Revision == h2.Revision, "intact compact draft still loads after operation damage probe");

        // Concurrent branch head movement causes Publish CAS failure without losing draft
        using (var lws = store.OpenLogicalWorkspace("main"))
        {
            var cs = lws.BeginChanges();
            cs.Write("other.txt", "moved-branch"u8);
            var moved = cs.Commit();
            Check(moved.Published, "concurrent branch commit advances head");
            var conflict = ws.Publish(h2.Revision);
            Check(!conflict.Published && conflict.Head == moved.Head,
                "compact Publish rejects stale branch head cleanly");
            Check(ReadString(ws, "sub/a.txt") == "hello", "failed compact Publish preserves intact draft");
        }
    }
}
