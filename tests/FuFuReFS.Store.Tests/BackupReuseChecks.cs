using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

internal static class BackupReuseChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Local backup reuse: " + label);
        Console.WriteLine("PASS local backup reuse: " + label);
    }

    private static byte[] Bytes(int count, uint seed)
    {
        var data = new byte[count];
        uint x = seed;
        for (int i = 0; i < count; i++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            data[i] = (byte)x;
        }
        return data;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), true);
    }

    private static int CorruptObjects(string backupRoot)
    {
        string objects = Path.Combine(backupRoot, "objects");
        var files = new List<string>();
        foreach (string area in new[] { "chunks", "recipes" })
        {
            string path = Path.Combine(objects, area);
            if (Directory.Exists(path)) files.AddRange(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories));
        }
        if (files.Count == 0) files.AddRange(Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories));
        int corrupted = 0;
        foreach (string file in files)
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length == 0) continue;
            int firstByte = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(firstByte ^ 0xFF));
            corrupted++;
        }
        return corrupted;
    }

    private static int SnapshotCount(string backupRoot) =>
        Directory.GetFiles(Path.Combine(backupRoot, "snapshots"), "*.json").Length;

    public static void Run(string root)
    {
        if (Directory.Exists(root)) ReFS.DeleteDirectory(root);
        Directory.CreateDirectory(root);
        string P(string name) => Path.Combine(root, name);
        string N(string path) => path.Replace('/', Path.DirectorySeparatorChar);

        // ---- Scenario 1: explicit opt-in, verified reuse, freshness, restore and collection ----
        string source = Directory.CreateDirectory(P("source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha-1");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        byte[] big = Bytes(300_000, 12345);
        File.WriteAllBytes(Path.Combine(source, "sub", "b.bin"), big);
        File.WriteAllText(Path.Combine(source, "dup1.txt"), "same-content");
        File.WriteAllText(Path.Combine(source, "dup2.txt"), "same-content");
        File.WriteAllText(Path.Combine(source, "kept.txt"), "kept-1");

        var store = SnapshotStore.Open(P("store"), new() { CompactEvery = 2 });
        var initial = store.Initialize("main", source);
        store.Pin(initial);
        GenerationId head1;
        using (var w = store.Fork("main", P("w1")))
        {
            File.WriteAllText(Path.Combine(w.Root, "a.txt"), "alpha-2");
            File.WriteAllText(Path.Combine(w.Root, "added.txt"), "added-1");
            head1 = w.Checkpoint().Id;
            Check(store.Publish(w, "main", initial).Published, "publish first edit");
        }

        Check(!LocalBackupOptions.Strict.ReuseVerifiedObjects && !new LocalBackupOptions().ReuseVerifiedObjects &&
            LocalBackupOptions.Incremental.ReuseVerifiedObjects, "verified reuse is an explicit opt-in");

        string backup = P("backup");
        var first = store.BackupTo(backup, LocalBackupOptions.Incremental);
        var firstManifest = LocalBackup.List(backup).Single();
        int unique = firstManifest.Files.Select(e => e.Receipt.Sha256).Distinct(StringComparer.Ordinal).Count();
        Check(first.Incremental && first.ReusedObjects == 0 && first.ReusedBytes == 0 &&
            first.ReadObjects == unique && first.ReadBytes == first.PayloadBytes && first.RejectedObjects == 0,
            "first incremental export reads every payload because no earlier snapshot exists");
        Check(first.FileCount == firstManifest.Files.Length && unique > 1 && SnapshotCount(backup) == 1,
            "first incremental export publishes a complete snapshot");

        var repeat = store.BackupTo(backup, LocalBackupOptions.Incremental);
        Check(repeat.Incremental && repeat.ReusedObjects == unique && repeat.ReusedBytes == repeat.PayloadBytes &&
            repeat.ReadObjects == 0 && repeat.ReadBytes == 0 && repeat.NewBytes == 0 && repeat.RejectedObjects == 0,
            "unchanged incremental export reuses every verified payload without reading its source");
        Check(SnapshotCount(backup) == 2 && repeat.SnapshotId != first.SnapshotId,
            "incremental snapshot is appended without replacing the earlier one");

        var strictRepeat = store.BackupTo(backup);
        Check(!strictRepeat.Incremental && strictRepeat.ReusedObjects == 0 && strictRepeat.ReusedBytes == 0 &&
            strictRepeat.ReadObjects == unique && strictRepeat.ReadBytes == strictRepeat.PayloadBytes &&
            strictRepeat.NewBytes == 0 && strictRepeat.RejectedObjects == 0,
            "default export stays strict and reads every payload");

        var repeatManifest = LocalBackup.List(backup).Single(s => s.Id == repeat.SnapshotId);
        var strictManifest = LocalBackup.List(backup).Single(s => s.Id == strictRepeat.SnapshotId);
        Check(repeatManifest.Metadata.SequenceEqual(strictManifest.Metadata) &&
            repeatManifest.Files.SequenceEqual(strictManifest.Files),
            "incremental manifest equals the strict manifest for the same store state");

        if (OperatingSystem.IsWindows())
        {
            var lockedEntry = firstManifest.Files.First(e => e.Path.EndsWith(N("b.bin"), StringComparison.Ordinal));
            string lockedSource = Path.Combine(store.Root, lockedEntry.Path);
            using (var hold = new FileStream(lockedSource, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var withoutSource = store.BackupTo(backup, LocalBackupOptions.Incremental);
                Check(withoutSource.ReusedObjects == unique && withoutSource.ReadObjects == 0 &&
                    withoutSource.NewBytes == 0, "incremental export does not open immutable owner sources");
                bool strictBlocked = false;
                try { store.BackupTo(backup, LocalBackupOptions.Strict); }
                catch (IOException) { strictBlocked = true; }
                Check(strictBlocked, "strict export still opens and reads every source");
            }
        }

        byte[] fresh = Bytes(180_000, 777);
        GenerationId head2;
        using (var w = store.Fork("main", P("w2")))
        {
            File.WriteAllText(Path.Combine(w.Root, "a.txt"), "alpha-3");
            File.WriteAllBytes(Path.Combine(w.Root, "fresh.bin"), fresh);
            head2 = w.Checkpoint().Id;
            Check(store.Publish(w, "main", head1).Published, "publish second edit");
        }
        var next = store.BackupTo(backup, LocalBackupOptions.Incremental);
        Check(next.Incremental && next.ReusedObjects > 0 && next.ReadObjects > 0 &&
            next.ReusedBytes + next.ReadBytes == next.PayloadBytes && next.NewBytes > 0 &&
            next.RejectedObjects == 0,
            "new generation payloads are read while unchanged immutable owners are reused");

        string restoredNext = P("restored-next");
        var restoredNextReport = LocalBackup.Restore(backup, next.SnapshotId, restoredNext);
        Check(restoredNextReport.SnapshotId == next.SnapshotId && Directory.Exists(restoredNext),
            "incremental snapshot restores into a new directory");
        var restoredStore = SnapshotStore.Open(restoredNext);
        Check(restoredStore.Head("main") == head2, "restored store keeps the published head");
        using (var reader = new StreamReader(restoredStore.OpenRead(head2, "a.txt")))
            Check(reader.ReadToEnd() == "alpha-3", "restored payload reflects the latest checkpoint");
        using (var stream = restoredStore.OpenRead(head2, "fresh.bin"))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            Check(copy.ToArray().SequenceEqual(fresh), "restored new payload matches its source");
        }
        using (var stream = restoredStore.OpenRead(initial, "sub/b.bin"))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            Check(copy.ToArray().SequenceEqual(big), "restored reused payload keeps the original bytes");
        }
        Check(LocalBackup.Verify(backup, next.SnapshotId).Objects > 0, "incremental snapshot verifies completely");

        // An earlier snapshot manifest is untrusted input: malformed content fails closed for reuse.
        string broken = P("broken-manifest");
        CopyTree(backup, broken);
        string invalidId = new('a', 32);
        File.WriteAllText(Path.Combine(broken, "snapshots", invalidId + ".json"), "{ not json");
        int brokenBefore = SnapshotCount(broken);
        bool malformedRejected = false;
        try { store.BackupTo(broken, LocalBackupOptions.Incremental); }
        catch (InvalidDataException) { malformedRejected = true; }
        Check(malformedRejected && SnapshotCount(broken) == brokenBefore,
            "incremental export fails closed when an earlier manifest is malformed");

        int totalSnapshots = SnapshotCount(backup);
        var keptAll = LocalBackup.Collect(backup);
        Check(keptAll.KeptSnapshots == totalSnapshots && keptAll.RemovedSnapshots == 0 && keptAll.KeptObjects > 0,
            "collection keeps every snapshot and its reused objects");
        Check(LocalBackup.Verify(backup, next.SnapshotId).Objects > 0, "incremental snapshot verifies after collection");
        var pruned = LocalBackup.Collect(backup, [next.SnapshotId]);
        Check(pruned.KeptSnapshots == 1 && pruned.RemovedSnapshots == totalSnapshots - 1 &&
            LocalBackup.List(backup).Single().Id == next.SnapshotId,
            "collection drops earlier snapshots before the chunk sweep");
        var prunedVerify = LocalBackup.Verify(backup, next.SnapshotId);
        Check(prunedVerify.Objects > 0, "reused objects survive pruning of the snapshot that first stored them");
        string afterPrune = P("restored-after-prune");
        var afterPruneReport = LocalBackup.Restore(backup, null, afterPrune);
        var afterStore = SnapshotStore.Open(afterPrune);
        using (var stream = afterStore.OpenRead(head2, "fresh.bin"))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            Check(afterPruneReport.SnapshotId == next.SnapshotId && copy.ToArray().SequenceEqual(fresh),
                "pruned incremental snapshot restores completely");
        }

        // ---- Scenario 2: trust boundary, strict source verification and metadata guard ----
        string trustSource = Directory.CreateDirectory(P("trust-source")).FullName;
        File.WriteAllText(Path.Combine(trustSource, "t.txt"), "trust-1");
        File.WriteAllBytes(Path.Combine(trustSource, "s.bin"), Bytes(120_000, 55));
        var trustStore = SnapshotStore.Open(P("trust-store"), new() { CompactEvery = 2 });
        var trustTip = trustStore.Initialize("main", trustSource);
        string trustBackup = P("trust-backup");
        var trustSeed = trustStore.BackupTo(trustBackup, LocalBackupOptions.Incremental);
        int trustUnique = trustSeed.ReadObjects;
        Check(trustSeed.ReusedObjects == 0 && trustUnique == 2, "trust scenario seeds two payload objects");

        var trustManifest = LocalBackup.List(trustBackup).Single(s => s.Id == trustSeed.SnapshotId);
        var trustEntry = trustManifest.Files.Single(e => e.Path.EndsWith(N("t.txt"), StringComparison.Ordinal));
        string trustFile = Path.Combine(trustStore.Root, trustEntry.Path);
        DateTime originalStamp = File.GetLastWriteTimeUtc(trustFile);
        var originalAttributes = File.GetAttributes(trustFile);
        File.SetAttributes(trustFile, originalAttributes & ~FileAttributes.ReadOnly);
        byte[] tampered = Encoding.UTF8.GetBytes("trust-2");
        Check(tampered.Length == new FileInfo(trustFile).Length, "tamper keeps the source length");
        File.WriteAllBytes(trustFile, tampered);
        File.SetLastWriteTimeUtc(trustFile, originalStamp);
        File.SetAttributes(trustFile, originalAttributes);

        bool strictRejected = false;
        try { trustStore.BackupTo(P("strict-tamper-root")); }
        catch (InvalidDataException) { strictRejected = true; }
        Check(strictRejected, "strict export reads the source and rejects the same-size edit");

        var trustReuse = trustStore.BackupTo(trustBackup, LocalBackupOptions.Incremental);
        Check(trustReuse.Incremental && trustReuse.ReusedObjects == trustUnique && trustReuse.ReadObjects == 0 &&
            trustReuse.NewBytes == 0 && trustReuse.RejectedObjects == 0,
            "incremental export trusts immutable owner metadata and skips the edited source");
        string trustRestored = P("trust-restored");
        LocalBackup.Restore(trustBackup, trustReuse.SnapshotId, trustRestored);
        var trustRestoredStore = SnapshotStore.Open(trustRestored);
        using (var reader = new StreamReader(trustRestoredStore.OpenRead(trustTip, "t.txt")))
            Check(reader.ReadToEnd() == "trust-1",
                "restored bytes come from the verified stored object, not the edited source");

        var touchedAttributes = File.GetAttributes(trustFile);
        File.SetAttributes(trustFile, touchedAttributes & ~FileAttributes.ReadOnly);
        File.SetLastWriteTimeUtc(trustFile, originalStamp.AddMinutes(5));
        File.SetAttributes(trustFile, touchedAttributes);
        int trustBefore = SnapshotCount(trustBackup);
        bool mismatchRejected = false;
        try { trustStore.BackupTo(trustBackup, LocalBackupOptions.Incremental); }
        catch (InvalidDataException) { mismatchRejected = true; }
        Check(mismatchRejected && SnapshotCount(trustBackup) == trustBefore,
            "a changed source timestamp forces a source read that rejects the edited payload");

        // ---- Scenario 3: a damaged stored object is never reused ----
        string damageSource = Directory.CreateDirectory(P("damage-source")).FullName;
        File.WriteAllText(Path.Combine(damageSource, "keep.txt"), "damage-keep");
        File.WriteAllBytes(Path.Combine(damageSource, "payload.bin"), Bytes(140_000, 99));
        var damageStore = SnapshotStore.Open(P("damage-store"), new() { CompactEvery = 2 });
        damageStore.Initialize("main", damageSource);
        string damageBackup = P("damage-backup");
        var damagedSeed = damageStore.BackupTo(damageBackup, LocalBackupOptions.Incremental);
        int damageUnique = damagedSeed.ReadObjects;
        Check(damagedSeed.ReusedObjects == 0 && damageUnique == 2, "damage scenario seeds two payload objects");

        string corruptRoot = P("damage-corrupt");
        CopyTree(damageBackup, corruptRoot);
        Check(CorruptObjects(corruptRoot) > 0, "corruption setup found stored objects");
        int corruptBefore = SnapshotCount(corruptRoot);
        bool corruptRejected = false;
        try { damageStore.BackupTo(corruptRoot, LocalBackupOptions.Incremental); }
        catch (Exception e) when (e is InvalidDataException or IOException) { corruptRejected = true; }
        Check(corruptRejected && SnapshotCount(corruptRoot) == corruptBefore,
            "incremental export never publishes a snapshot over corrupted stored objects");

        string missingRoot = P("damage-missing-recipe");
        CopyTree(damageBackup, missingRoot);
        var missingManifest = LocalBackup.List(missingRoot).Single();
        var missingEntry = missingManifest.Files.Single(e =>
            e.Path.EndsWith(N("payload.bin"), StringComparison.Ordinal));
        string recipe = Path.Combine(missingRoot, "objects", "recipes",
            missingEntry.Receipt.Sha256[..2], missingEntry.Receipt.Sha256);
        File.Delete(recipe);
        var repaired = damageStore.BackupTo(missingRoot, LocalBackupOptions.Incremental);
        Check(repaired.RejectedObjects == 1 && repaired.ReadObjects == 1 &&
            repaired.ReusedObjects == damageUnique - 1 && repaired.NewBytes == 0 &&
            repaired.PayloadBytes == damagedSeed.PayloadBytes,
            "a missing stored object is not reused; the fallback reads the source and records the rejection");
        Check(LocalBackup.Verify(missingRoot, repaired.SnapshotId).Objects > 0,
            "fallback export verifies after recreating the missing object");
        string repairedRestore = P("damage-restored");
        var repairedReport = LocalBackup.Restore(missingRoot, repaired.SnapshotId, repairedRestore);
        var repairedStore = SnapshotStore.Open(repairedRestore);
        using (var stream = repairedStore.OpenRead(damageStore.Head("main"), "payload.bin"))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            Check(repairedReport.FileCount == 2 && copy.ToArray().SequenceEqual(Bytes(140_000, 99)),
                "fallback snapshot restores the original payload");
        }
    }
}
