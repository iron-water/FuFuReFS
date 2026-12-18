using System.Security.Cryptography;
using FuFuReFS;
using FuFuReFS.Store;

internal static class RangeChecks
{
    internal static void Run(string root, bool native)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var caps = ReFS.Probe(source);
        bool nativeRange = native || (OperatingSystem.IsLinux() && caps.SupportsBlockCloning && caps.ClusterBytes > 0);
        int block = nativeRange ? checked((int)caps.ClusterBytes) : 4096;
        var original = new byte[block * 5 + 7];
        var random = new Random(20261216);
        random.NextBytes(original);
        File.WriteAllBytes(Path.Combine(source, "source"), original);
        File.WriteAllBytes(Path.Combine(source, "empty"), []);
        var db = SnapshotStore.Open(Path.Combine(root, "store"), new()
        {
            CollectTimings = true, CompactEvery = 4,
            CloneOptions = new() { Mode = nativeRange ? CloneMode.RequireBlockClone : CloneMode.PhysicalCopy }
        });
        var seed = db.Initialize("main", source);
        using var view = db.CreateLogicalWorkspace("test", seed);
        void Splice(int offset, int remove, byte[] value, int expectedBlocks)
        {
            byte[] expected = [.. original.AsSpan(0, offset), .. value, .. original.AsSpan(offset + remove)];
            db.TakeTimings();
            using var batch = view.BeginChanges();
            batch.Copy("source", "temporary");
            batch.ReplaceRange("temporary", offset, remove, value);
            batch.Move("temporary", "final");
            Array.Fill(value, (byte)13);
            Require(batch.Commit().Published, "publish");
            var save = db.TakeTimings().Single(t => t.Phase == StorePhase.Save);
            // A batch splices by staging a new payload in SnapshotStore.WriteRecipe, duplicating aligned
            // source spans via FSCTL_DUPLICATE_EXTENTS_TO_FILE(_EX) on Windows and FICLONERANGE on Linux.
            // macOS clonefile shares whole files only, so macOS still writes spliced spans bytewise.
            long cloned = nativeRange && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) ? (long)expectedBlocks * block : 0;
            Require(save.ClonedBytes == cloned && save.CopiedBytes == expected.Length - cloned &&
                save.HashedBytes == original.Length + expected.Length, $"byte accounting at offset {offset}: {save}");
            using var stream = SnapshotStore.Open(db.Root).OpenRead(view.Head, "final");
            Require(SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(expected)), "stored bytes");
            using var clean = view.BeginChanges();
            clean.Delete("final");
            Require(clean.Commit().Published, "delete");
        }
        Splice(block, block, new byte[block], 4);
        Splice(block + 1, 1, [71], 4);
        Splice(block - 1, 2, [3, 5], 3);
        Splice(0, 0, new byte[block], 5); // Both source and destination offsets can differ.
        Splice(block, block, [], 4);
        Splice(block + 1, 0, [1], 1);
        Splice(original.Length, 0, [4, 5], 5);
        Splice(0, original.Length, [], 0);
        using (var batch = view.BeginChanges())
        {
            batch.ReplaceRange("empty", 0, 0, [1, 2]);
            batch.ReplaceRange("empty", 0, 2, []);
            batch.ReplaceRange("empty", 0, 0, [7]);
            var reference = original.ToList();
            for (int i = 0; i < 64; i++)
            {
                int offset = random.Next(reference.Count + 1), n = random.Next(Math.Min(reference.Count - offset, 193) + 1);
                byte[] insert = new byte[random.Next(200)];
                random.NextBytes(insert);
                batch.ReplaceRange("source", offset, n, insert);
                reference.RemoveRange(offset, n);
                reference.InsertRange(offset, insert);
            }
            Require(batch.Commit().Published, "composite splice");
            using var file = view.OpenRead("source");
            using var empty = view.OpenRead("empty");
            Require(empty.Length == 1 && empty.ReadByte() == 7 &&
                SHA256.HashData(file).AsSpan().SequenceEqual(SHA256.HashData(reference.ToArray())), "composite bytes");
        }
        var path = Path.Combine(db.Root, "generations", seed.Value, "files", "source");
        var flags = File.GetAttributes(path);
        File.SetAttributes(path, flags & ~FileAttributes.ReadOnly);
        using (var file = File.OpenWrite(path)) file.WriteByte((byte)~original[0]);
        File.SetAttributes(path, flags);
        using var damaged = db.BeginChanges("main", seed);
        damaged.ReplaceRange("source", 0, 1, [0]);
        try { damaged.Commit(); throw new Exception("Damaged removed bytes accepted"); }
        catch (InvalidDataException) { Require(db.Head("main") == seed, "corruption rejected"); }
        Require(!Directory.EnumerateDirectories(Path.Combine(db.Root, "generations"), "*.building").Any(), "failure cleanup");
        Console.WriteLine("PASS Range edits, aligned and shifted spans, alias isolation, removed-byte corruption");
        LargeSpliceCheck(Path.Combine(root, "large-splice"), nativeRange, block);
        TextAndReads(Path.Combine(root, "reads"), native);
        LinkGuards(Path.Combine(root, "links"));
        LogicalBranches(Path.Combine(root, "branches"));
    }

    private static void LargeSpliceCheck(string root, bool native, int block)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        int len = 9 * 1024 * 1024 + 13; // >= 8 MiB exercises WriteLargeSplice on both Windows ReFS and Linux FICLONERANGE.
        var original = new byte[len];
        new Random(20261218).NextBytes(original);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), original);
        var db = SnapshotStore.Open(Path.Combine(root, "store"), new()
        {
            CollectTimings = true,
            CloneOptions = new() { Mode = native ? CloneMode.RequireBlockClone : CloneMode.PhysicalCopy }
        });
        var seed = db.Initialize("main", source);
        using var view = db.CreateLogicalWorkspace("work", seed);
        db.TakeTimings();
        byte[] patch = [0xDE, 0xAD, 0xBE, 0xEF];
        int patchOffset = 4 * 1024 * 1024 + 5;
        using (var batch = view.BeginChanges())
        {
            batch.ReplaceRange("big.bin", patchOffset, patch.Length, patch);
            Require(batch.Commit().Published, "large splice publish");
        }
        var save = db.TakeTimings().Single(t => t.Phase == StorePhase.Save);
        long tailStart = patchOffset + patch.Length;
        long tailLeading = (block - tailStart % block) % block;
        long tailRem = (len - tailStart) - tailLeading;
        long expectedExact = native && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            ? (patchOffset - patchOffset % block) + (tailRem - tailRem % block)
            : 0;
        Require(save.ClonedBytes == expectedExact && save.CopiedBytes == len - expectedExact,
            $"large splice cloned accounting (expected={expectedExact}, actual={save.ClonedBytes}, block={block})");
        var expected = (byte[])original.Clone();
        patch.CopyTo(expected, patchOffset);
        using var read = SnapshotStore.Open(db.Root).OpenRead(view.Head, "big.bin");
        Require(SHA256.HashData(read).AsSpan().SequenceEqual(SHA256.HashData(expected)), "large splice verified bytes");
        Console.WriteLine("PASS Large >=8 MiB splice via native range cloning");
    }

    private static void TextAndReads(string root, bool native)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source", "sub")).FullName;
        File.WriteAllBytes(Path.Combine(source, "a.txt"), "\uFEFF蓝\r\nred\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(source, "bad"), [255, 0, 82]);
        var db = SnapshotStore.Open(Path.Combine(root, "db"));
        var seed = db.Initialize("main", Path.GetDirectoryName(source)!);
        using var view = db.CreateLogicalWorkspace("work", seed);
        using var stale = view.BeginChanges();
        using (var edit = view.BeginChanges())
        {
            edit.EditText("sub/a.txt", "蓝", "蓝色");
            edit.EditText("sub/a.txt", "色\r\nred", "天\r\nred red");
            edit.Write("sub/new.txt", "one"u8);
            edit.EditText("sub/new.txt", "one", "two");
            Require(edit.Commit().Published, "ordered text edits");
        }
        var before = view.Head;
        Require(stale.Commit() == new PublishResult(false, before), "stale batch on the same logical session");
        using (var unchanged = view.BeginChanges())
        {
            unchanged.Write("sub/new.txt", "two"u8);
            unchanged.Move("sub/a.txt", "tmp");
            unchanged.Move("tmp", "sub/a.txt");
            Require(unchanged.Commit() is { Published: true } kept && kept.Head == before, "verified no-op");
        }
        using (var edit = view.BeginChanges())
        {
            edit.EditText("sub/a.txt", "red", "blue");
            try { edit.Commit(); throw new Exception("ambiguous match accepted"); }
            catch (InvalidDataException) { Require(view.Head == before, "ambiguous edit"); }
        }
        if (OperatingSystem.IsWindows())
        {
            using var edit = view.BeginChanges();
            edit.CreateDirectory("sub/COM¹.txt");
            try { edit.Commit(); throw new Exception("reserved name accepted"); }
            catch (ArgumentException) { Require(view.Head == before, "device path"); }
        }
        using (var stream = view.OpenRead("sub/a.txt"))
        {
            byte[] expected = "\uFEFF蓝天\r\nred red\n"u8.ToArray();
            Require(stream.Length == expected.Length && SHA256.HashData(stream).AsSpan().SequenceEqual(SHA256.HashData(expected)), "exact UTF-8");
        }
        Require(view.Stat("sub")?.Kind == EntryKind.Directory && view.Stat("missing") == null &&
            view.ListDirectory().Count == 1 && view.ListDirectory("sub").Count == 3 && view.Glob("**/*.txt").Count == 2, "logical namespace");
        Require(view.FindText("RED", ignoreCase: true).Single() == new TextMatch(Path.Combine("sub", "a.txt"), 2, 1) &&
            view.FindText("蓝", maxFileBytes: 2).Count == 0 && view.FindText("蓝").Single().Column == 1, "bounded search");
        int visited = 0;
        view.VisitFiles((_, file) => { Require(file.ReadByte() == 't', "filtered file"); visited++; }, e => e.RelativePath.EndsWith("new.txt"));
        Require(visited == 1 && db.Head("main") == seed, "branch isolation");
        if (native)
        {
            using var pool = db.EnableWorkspaceReuse("work");
            string path = view.GetExecutionRoot(Path.Combine(root, "exec"));
            File.WriteAllText(Path.Combine(path, "sub", "new.txt"), "local");
            using var remote = db.BeginChanges("work", before);
            remote.Write("sub/new.txt", "remote"u8);
            var result = remote.Commit();
            Require(result.Published && view.ReforkExecution() == result.Head && view.ExecutionRoot == path &&
                File.ReadAllText(Path.Combine(path, "sub", "new.txt")) == "remote", "fixed path handoff");
            pool.Dispose();
            try { view.ReforkExecution(); throw new Exception("refork after pool shutdown"); }
            catch (ObjectDisposedException) { Require(view.GetExecutionRoot(path) == path, "refused handoff retains old lease"); }
            view.DiscardExecution();
        }
        Console.WriteLine("PASS Logical text edits, namespace, filtered visits and bounded searches");
    }

    private static void LinkGuards(string root)
    {
        string tree = Directory.CreateDirectory(Path.Combine(root, "source", "tree")).FullName;
        File.WriteAllText(Path.Combine(tree, "data"), "seed");
        try { File.CreateSymbolicLink(Path.Combine(tree, "alias"), "data"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine("SKIP Logical link protection: " + e.Message);
            return;
        }
        var db = SnapshotStore.Open(Path.Combine(root, "db"), new() { ReadIndexCacheEntries = 0 });
        var seed = db.Initialize("main", Path.GetDirectoryName(tree)!);
        using var view = db.OpenLogicalWorkspace("main");
        Require(view.Stat("tree/alias")?.Kind == EntryKind.FileLink && view.Glob("**").Count == 1, "link metadata");
        Action<ChangeSet>[] attempts = [b => b.Write("tree/alias", [1]), b => b.Copy("tree", "copy"),
            b => b.Move("tree", "moved"), b => b.Delete("tree", recursive: true)];
        foreach (var apply in attempts)
        {
            using var batch = view.BeginChanges();
            batch.Write("first", [0]);
            apply(batch);
            try { batch.Commit(); throw new Exception("link mutation accepted"); }
            catch (IOException) { Require(db.Head("main") == seed, "link guard"); }
        }
        using var valid = view.BeginChanges();
        valid.Write("tree/data", "edited"u8);
        Require(valid.Commit().Published && view.Stat("tree/alias")?.LinkTarget == "data", "unrelated link preserved");
        Console.WriteLine("PASS Logical link protection and uncached transaction");
    }

    private static void LogicalBranches(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a"), "alpha");
        File.WriteAllText(Path.Combine(source, "b"), "beta");
        var db = SnapshotStore.Open(Path.Combine(root, "db"), new() { CollectTimings = true });
        var g0 = db.Initialize("main", source);
        string Read(Stream stream) { using var reader = new StreamReader(stream); return reader.ReadToEnd(); }
        using var first = db.CreateLogicalWorkspace("first", g0);
        using (var batch = first.BeginChanges())
        {
            batch.Write("a", "one"u8);
            Require(batch.Commit().Published, "first direct transaction");
        }
        using (var batch = first.BeginChanges())
        {
            batch.Write("b", "two"u8);
            Require(batch.Commit().Published, "second direct transaction");
        }
        db.TakeTimings();
        using var second = db.CreateLogicalWorkspace("second", g0);
        using (var batch = second.BeginChanges())
        {
            batch.Write("b", "second"u8);
            Require(batch.Commit().Published, "second branch edit");
        }
        Require(Read(db.OpenRead(g0, "a")) == "alpha" && Read(db.OpenRead(g0, "b")) == "beta",
            "old baseline reads stay original");
        Require(Read(second.OpenRead("a")) == "alpha" && Read(second.OpenRead("b")) == "second",
            "second branch reads are independent");
        var phases = db.TakeTimings();
        long Count(StorePhase phase) => phases.Where(t => t.Phase == phase).Sum(t => t.Calls);
        Require(Count(StorePhase.LoadIndex) == 0 && Count(StorePhase.ValidateReadIndex) >= 2,
            "second branch from the old baseline validates the cache without a fresh load");
        string manifest = Path.Combine(db.Root, "generations", g0.Value, "manifest.bin");
        var original = File.ReadAllBytes(manifest);
        var stamp = File.GetLastWriteTimeUtc(manifest);
        var flags = File.GetAttributes(manifest);
        File.SetAttributes(manifest, flags & ~FileAttributes.ReadOnly);
        try
        {
            var corrupt = original.ToArray();
            corrupt[^1] ^= 1;
            File.WriteAllBytes(manifest, corrupt);
            File.SetLastWriteTimeUtc(manifest, stamp);
            try { db.CreateLogicalWorkspace("third", g0); throw new Exception("Tampered baseline accepted"); }
            catch (InvalidDataException) { Require(!db.TryHead("third", out _), "tampered baseline refuses a new branch"); }
        }
        finally
        {
            File.WriteAllBytes(manifest, original);
            File.SetLastWriteTimeUtc(manifest, stamp);
            File.SetAttributes(manifest, flags);
        }
        using var third = db.CreateLogicalWorkspace("third", g0);
        using (var batch = third.BeginChanges())
        {
            batch.Write("b", "third"u8);
            Require(batch.Commit().Published, "restored baseline branch edit");
        }
        Require(Read(third.OpenRead("a")) == "alpha" && Read(third.OpenRead("b")) == "third",
            "restored baseline creates a usable branch");
        var uncached = SnapshotStore.Open(db.Root, new() { CollectTimings = true, ReadIndexCacheEntries = 0 });
        using var plain = uncached.CreateLogicalWorkspace("disabled", g0);
        Require(uncached.TakeTimings().Single() is { Phase: StorePhase.LoadIndex, Calls: 1 },
            "disabled cache reloads the baseline");
        var bounded = SnapshotStore.Open(db.Root, new() { CollectTimings = true, ReadIndexCacheEntries = 1 });
        using var tight = bounded.CreateLogicalWorkspace("tight", g0);
        using (var batch = tight.BeginChanges())
        {
            batch.Write("a", "tight"u8);
            Require(batch.Commit().Published, "over-budget branch edit");
        }
        bounded.TakeTimings();
        using var sibling = bounded.CreateLogicalWorkspace("tight2", g0);
        Require(bounded.TakeTimings().Single() is { Phase: StorePhase.LoadIndex, Calls: 1 },
            "an over-budget cache cannot share the baseline");
        Console.WriteLine("PASS Logical branches share a validated baseline, reject tampering and reload without cache");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Range checks: " + message);
    }
}
