using FuFuReFS;
using FuFuReFS.Store;

internal static class BulkForkChecks
{
    internal static void Run(string root, bool native)
    {
        WholeTree(root, native);
        ReadAhead(root, native);
        if (native) ImportBatches(root);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string name, string existing, IntPtr security);

    private static void ImportBatches(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "batches")).FullName;
        string db = Path.Combine(root, "batches-db");
        const int count = 1025;
        for (int i = 0; i < count; i++) File.WriteAllBytes(Path.Combine(source, $"f{i:D4}"), BitConverter.GetBytes(i));
        var options = new StoreOptions { CollectTimings = true, CloneOptions = new() { MaxParallelism = 6 } };
        var store = SnapshotStore.Open(db, options);
        string generations = Path.Combine(db, "generations");
        // A failure near the end of the scan must drain any outstanding batch before removing its private tree.
        using (File.Open(Directory.EnumerateFiles(source).Last(), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { store.Initialize("main", source); throw new Exception("locked file accepted"); }
            catch (IOException) { }
            Check(!store.TryHead("main", out _) && !Directory.EnumerateFileSystemEntries(generations).Any(),
                "a failed initial scan drains all staged files and publishes nothing");
        }
        store.TakeTimings();
        var id = store.Initialize("main", source);
        var phases = store.TakeTimings().ToDictionary(t => t.Phase);
        var save = phases[StorePhase.Save];
        Check(save.Calls >= 3 && save.FallbackCount == 0 && save.HashedBytes == 4 * count &&
            save.CopiedBytes == 4 * count && phases[StorePhase.Scan].HashedBytes == 4 * count &&
            phases[StorePhase.PublishManifest].Calls == 1 && SnapshotStore.Open(db).Manifest(id).RootHash ==
            ReFS.CaptureManifest(source, true).RootHash, "bounded import verifies each byte twice and publishes once");
        var limited = SnapshotStore.Open(db, options with { MaxFiles = count - 1 });
        try { limited.Initialize("limited", source); throw new Exception("file quota ignored"); }
        catch (NotSupportedException) { }
        Check(!limited.TakeTimings().Any(t => t.Phase == StorePhase.Save) && !limited.TryHead("limited", out _),
            "limited initial imports check quotas before any staging");
        if (!CreateHardLinkW(Path.Combine(source, "alias"), Path.Combine(source, "f0000"), IntPtr.Zero))
        {
            int error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (error is not (1 or 5 or 50)) throw new System.ComponentModel.Win32Exception(error);
            Console.WriteLine("SKIP import with ambiguous IDs (hard links unavailable)");
            return;
        }
        var other = store.Initialize("alias", source);
        var retry = store.TakeTimings().Single(t => t.Phase == StorePhase.Save);
        Check(retry.FallbackCount == 1 && retry.HashedBytes > 4 * (count + 1) &&
            !Directory.EnumerateDirectories(generations, "*.building").Any() &&
            SnapshotStore.Open(db).Manifest(other).RootHash == ReFS.CaptureManifest(source, true).RootHash,
            "ambiguous import identities discard speculative data and fully restage");
    }

    private static void WholeTree(string root, bool native)
    {
        string source = Path.Combine(root, "source");
        string dir = Directory.CreateDirectory(Path.Combine(source, "old")).FullName;
        var sizes = new[] { 0, 1, 4095, 4096, 4097, 65535, 65536, 65537 };
        const int count = 256;
        var stamp = new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var random = new Random(182);
        long total = 0;
        for (int i = 0; i < count; i++)
        {
            var bytes = new byte[i < sizes.Length ? sizes[i] : i];
            total += bytes.Length;
            random.NextBytes(bytes);
            var path = Path.Combine(dir, i.ToString());
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
        }
        string db = Path.Combine(root, "bulk-db");
        string work = Path.Combine(root, "bulk-work");
        var store = SnapshotStore.Open(db, new() { CollectTimings = true, CloneOptions = new() { MaxParallelism = 4 } });
        var id = store.Initialize("main", source);
        var phases = store.TakeTimings().ToDictionary(t => t.Phase);
        Check(phases[StorePhase.Scan].HashedBytes == total && phases[StorePhase.Save].HashedBytes == total &&
            phases[StorePhase.PublishManifest].Calls == 1, "bulk encodes once and verifies both copies");
        if (OperatingSystem.IsWindows())
        {
            var files = Path.Combine(db, "generations", id.Value, "files", "old");
            Check(Enumerable.Range(0, sizes.Length).All(i =>
            {
                var name = Path.Combine(files, i.ToString());
                return File.GetLastWriteTimeUtc(name) == stamp && File.GetAttributes(name).HasFlag(FileAttributes.ReadOnly);
            }), "staged timestamps and seals including zero and short tails");
        }
        using (var ws = store.Fork(id, work))
        {
            Check(ReFS.CaptureManifest(work, true).RootHash == ReFS.CaptureManifest(source, true).RootHash,
                "cold fork preserves file bytes and timestamps across the small-read boundary");
            Directory.Move(Path.Combine(work, "old"), Path.Combine(work, "new"));
            string edited = Path.Combine(work, "new", "4");
            using (var file = File.OpenWrite(edited)) { file.Position = 4096; file.WriteByte(42); }
            File.SetLastWriteTimeUtc(edited, stamp);
            var renamed = ws.Checkpoint();
            var revision = store.GetRevision(renamed.Id);
            Check(renamed.ChangedPaths == 2 * (count + 1) && revision.StorageParent == null &&
                revision.LogicalParents.Single() == id && !revision.HistoryTruncated && (!native ||
                renamed.Incremental && renamed.HashedFiles == 1 && renamed.ReusedHashes == count - 1),
                "whole-tree rename keeps ancestry and catches a same-time write");
            Check(store.Publish(ws, "main", id).Published, "publish independent storage root");
        }
        var reopened = SnapshotStore.Open(db);
        using var later = reopened.OpenWorkspace(work);
        Check(reopened.Manifest(later.Current).RootHash == ReFS.CaptureManifest(work, true).RootHash &&
            reopened.Manifest(id).GetEntry(Path.Combine("old", "3")) != null, "both namespaces reopen after rename");
        reopened.CollectGarbage(new() { CurrentOnly = true });
        using (var check = reopened.Fork(later.Current, Path.Combine(root, "second")))
        {
            Check(ReFS.CaptureManifest(check.Root, true).RootHash == ReFS.CaptureManifest(work, true).RootHash,
                "retained owners survive truncation and restore");
            check.Destroy();
        }
        ReFS.DeleteDirectory(Path.Combine(work, "new"));
        var deleted = later.Checkpoint();
        Check(deleted.ChangedPaths == count + 1 && (!native || deleted.Incremental) &&
            reopened.Manifest(deleted.Id).Entries.Count == 0, "whole-tree delete leaves no inherited entries");
        later.Destroy();
    }

    private static void ReadAhead(string root, bool native)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "large")).FullName;
        string db = Path.Combine(root, "read-db");
        try { SnapshotStore.Open(db, new() { ForkReadAheadBytes = -1 }); throw new Exception("negative budget accepted"); }
        catch (ArgumentOutOfRangeException) { }
        const int size = (8 << 20) + 7;
        byte[] content = new byte[size];
        new Random(38).NextBytes(content);
        File.WriteAllBytes(Path.Combine(source, "first"), content);
        File.WriteAllBytes(Path.Combine(source, "second"), content);
        var id = SnapshotStore.Open(db).Initialize("main", source);
        foreach (long budget in new long[] { 0, size - 1, size, 2 * size })
        {
            var store = SnapshotStore.Open(db, new() { ForkReadAheadBytes = budget, CollectTimings = true });
            using var w = store.Fork(id, Path.Combine(root, "read-work"));
            var apply = store.TakeTimings().Single(t => t.Phase == StorePhase.Apply);
            Check(apply.ReadAheadBytes == (native ? budget / size * size : 0) && apply.HashedBytes == 0 &&
                apply.ClonedBytes + apply.CopiedBytes == size * 2 && w.Checkpoint().ChangedPaths == 0,
                "read-ahead is bounded across workers and never billed as a copy: " + budget);
            w.Destroy();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
