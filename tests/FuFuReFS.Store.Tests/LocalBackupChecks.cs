using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

internal static class LocalBackupChecks
{
    private const FileAttributes Mask =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Local backup: " + label);
        Console.WriteLine("PASS local backup: " + label);
    }

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F'));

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

    public static void Run(string root)
    {
        if (Directory.Exists(root)) ReFS.DeleteDirectory(root);
        Directory.CreateDirectory(root);
        string P(string name) => Path.Combine(root, name);
        string N(string path) => path.Replace('/', Path.DirectorySeparatorChar);
        var stamp = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var pinStamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        string source = Directory.CreateDirectory(P("source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha-1");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        byte[] big = Bytes(300_000, 12345);
        File.WriteAllBytes(Path.Combine(source, "sub", "b.bin"), big);
        File.WriteAllText(Path.Combine(source, "dup1.txt"), "same-content");
        File.WriteAllText(Path.Combine(source, "dup2.txt"), "same-content");
        File.WriteAllBytes(Path.Combine(source, "empty.bin"), []);
        string keptSource = Path.Combine(source, "kept.txt");
        File.WriteAllText(keptSource, "kept-1");
        File.SetLastWriteTimeUtc(keptSource, stamp);
        if (OperatingSystem.IsWindows())
            File.SetAttributes(keptSource, File.GetAttributes(keptSource) | FileAttributes.Hidden);

        var store = SnapshotStore.Open(P("store"), new() { CompactEvery = 2 });
        var initial = store.Initialize("main", source);
        store.Pin(initial);
        string pinFile = Directory.GetFiles(Path.Combine(P("store"), "pins"), "*.json").Single();
        File.SetLastWriteTimeUtc(pinFile, pinStamp);
        if (OperatingSystem.IsWindows()) File.SetAttributes(pinFile, File.GetAttributes(pinFile) | FileAttributes.Hidden);
        GenerationId head1;
        using (var w = store.Fork("main", P("w1")))
        {
            File.WriteAllText(Path.Combine(w.Root, "a.txt"), "alpha-2");
            File.WriteAllText(Path.Combine(w.Root, "added.txt"), "added-1");
            head1 = w.Checkpoint().Id;
            Check(store.Publish(w, "main", initial).Published, "publish first edit");
        }
        store.CreateBranch("side", initial);

        // Reject overlapping store and backup roots without creating anything.
        string insideStore = Path.Combine(P("store"), "inside-backup");
        bool overlap = false;
        try { store.BackupTo(insideStore); }
        catch (IOException) { overlap = true; }
        Check(overlap && !Directory.Exists(insideStore), "backup root must be disjoint from the store");

        string backup = P("backup");
        var first = store.BackupTo(backup);
        Check(first.MetadataCount > 0 && first.FileCount > 0 && first.PayloadBytes > 0 && first.NewBytes > 0,
            "create snapshot exports metadata and payloads");
        Check(Directory.EnumerateFiles(Path.Combine(backup, "snapshots"), "*.json").Count() == 1 &&
            Directory.Exists(Path.Combine(backup, "objects")) && File.Exists(Path.Combine(backup, "format")),
            "snapshot manifest is published atomically under a recognized root");
        var listed = LocalBackup.List(backup);
        Check(listed.Count == 1 && listed[0].Id == first.SnapshotId && listed[0].Metadata.Length == first.MetadataCount &&
            listed[0].Files.Length == first.FileCount, "list returns the published manifest");
        var manifest = listed[0];
        Check(Digest(manifest.Digest) && manifest.Metadata.Concat(manifest.Files).All(e => Digest(e.Receipt.Sha256) &&
            !string.IsNullOrEmpty(e.Receipt.MerkleRoot) && e.Receipt.Length >= 0), "manifest stores checksummed chunk receipts");
        Check(manifest.Metadata.Any(e => e.Path == "format") &&
            manifest.Metadata.Count(e => e.Path.StartsWith(N("heads/"), StringComparison.Ordinal)) == 2 &&
            manifest.Metadata.Any(e => e.Path.StartsWith(N("pins/"), StringComparison.Ordinal)) &&
            manifest.Metadata.All(e => !e.Path.StartsWith(N("workspaces/"), StringComparison.Ordinal)) &&
            manifest.Metadata.Any(e => e.Path.StartsWith(N("generations/"), StringComparison.Ordinal) &&
                e.Path.EndsWith(N("/manifest.bin"), StringComparison.Ordinal)),
            "manifest covers format, heads, pins and generation manifests but excludes workspace bindings");
        var formatEntry = manifest.Metadata.Single(e => e.Path == "format");
        Check(formatEntry.LastWriteUtcTicks == File.GetLastWriteTimeUtc(Path.Combine(P("store"), "format")).Ticks &&
            (formatEntry.Attributes & ~Mask) == 0, "metadata entries export timestamps and portable attributes");
        var pinEntry = manifest.Metadata.Single(e => e.Path == N("pins/" + initial.Value + ".json"));
        Check(pinEntry.LastWriteUtcTicks == pinStamp.Ticks && pinEntry.Attributes == (File.GetAttributes(pinFile) & Mask) &&
            (!OperatingSystem.IsWindows() || (pinEntry.Attributes & FileAttributes.Hidden) != 0),
            "metadata timestamps and attributes are exported");
        string dupDigest = Convert.ToHexString(SHA256.HashData("same-content"u8));
        var dupEntries = manifest.Files.Where(e => e.Receipt.Sha256 == dupDigest).ToArray();
        Check(dupEntries.Length == 2 && dupEntries[0].Receipt == dupEntries[1].Receipt &&
            dupEntries[0].Path != dupEntries[1].Path, "duplicate payloads share one receipt across restore paths");
        var keptEntry = manifest.Files.Single(e => e.Path == N("generations/" + initial.Value + "/files/kept.txt"));
        Check(keptEntry.LastWriteUtcTicks == stamp.Ticks &&
            keptEntry.Attributes == (File.GetAttributes(Path.Combine(store.Root, keptEntry.Path)) & Mask) &&
            (keptEntry.Attributes & FileAttributes.ReadOnly) != 0,
            "payload entries export timestamps and attributes");
        Check(manifest.Files.All(e => e.Path.StartsWith(N("generations/"), StringComparison.Ordinal) &&
            e.Path.Contains(N("/files/"), StringComparison.Ordinal)), "payload paths stay inside generation owners");

        // Backup root recognition: foreign directories are untouched, empty/partial roots initialize,
        // and missing managed areas are never silently created.
        string foreign = Directory.CreateDirectory(P("foreign")).FullName;
        File.WriteAllText(Path.Combine(foreign, "keep.txt"), "user-data");
        bool foreignRejected = false;
        try { store.BackupTo(foreign); }
        catch (IOException) { foreignRejected = true; }
        Check(foreignRejected && File.ReadAllText(Path.Combine(foreign, "keep.txt")) == "user-data" &&
            !File.Exists(Path.Combine(foreign, "format")) && !File.Exists(Path.Combine(foreign, ".backup.lock")) &&
            !Directory.Exists(Path.Combine(foreign, "objects")) && !Directory.Exists(Path.Combine(foreign, "snapshots")),
            "backup refuses an unrecognized non-empty directory without touching it");
        bool foreignList = false;
        try { LocalBackup.List(foreign); }
        catch (IOException) { foreignList = true; }
        Check(foreignList && !File.Exists(Path.Combine(foreign, ".backup.lock")),
            "reading refuses an unrecognized directory without creating a lock");
        string fresh = Directory.CreateDirectory(P("fresh-root")).FullName;
        var freshReport = store.BackupTo(fresh);
        Check(File.Exists(Path.Combine(fresh, "format")) && LocalBackup.Verify(fresh, freshReport.SnapshotId).Objects > 0,
            "an empty existing directory initializes as a backup root");
        string partial = Directory.CreateDirectory(P("partial-root")).FullName;
        Directory.CreateDirectory(Path.Combine(partial, "snapshots"));
        Directory.CreateDirectory(Path.Combine(partial, "objects"));
        File.WriteAllText(Path.Combine(partial, ".backup.lock"), "");
        var partialReport = store.BackupTo(partial);
        Check(LocalBackup.Verify(partial, partialReport.SnapshotId).Objects > 0,
            "interrupted initialization resumes without adopting user content");
        string partialChunkRoot = Directory.CreateDirectory(P("partial-chunk-root")).FullName;
        Directory.CreateDirectory(Path.Combine(partialChunkRoot, "snapshots"));
        File.WriteAllText(Path.Combine(partialChunkRoot, ".backup.lock"), "");
        _ = new ChunkStore(Path.Combine(partialChunkRoot, "objects"));
        var partialChunkReport = store.BackupTo(partialChunkRoot);
        Check(LocalBackup.Verify(partialChunkRoot, partialChunkReport.SnapshotId).Objects > 0,
            "interrupted initialization resumes after the object store was created");

        // Publishing the snapshot itself completed; a stale temporary write from an interrupted run is ignored.
        string leftover = Path.Combine(backup, "snapshots", "." + new string('b', 32) + ".json.1234.tmp");
        File.WriteAllText(leftover, "partial");
        Check(LocalBackup.List(backup).Count == 1, "stale temporary manifests are ignored");

        var repeat = store.BackupTo(backup);
        Check(repeat.NewBytes == 0 && repeat.SnapshotId != first.SnapshotId, "unchanged re-run reuses stored objects");
        Check(LocalBackup.List(backup).Count == 2, "incremental backups keep old snapshots");
        File.Delete(leftover);

        byte[] freshBytes = Bytes(150_000, 777);
        GenerationId head2;
        using (var w = store.Fork("main", P("w2")))
        {
            File.WriteAllText(Path.Combine(w.Root, "added.txt"), "added-2");
            File.WriteAllBytes(Path.Combine(w.Root, "fresh.bin"), freshBytes);
            head2 = w.Checkpoint().Id;
            Check(store.Publish(w, "main", head1).Published, "publish second edit");
        }
        GenerationId privateTip;
        using (var privateWork = store.Fork("side", P("unpublished")))
        {
            File.WriteAllText(Path.Combine(privateWork.Root, "private.txt"), "unpublished checkpoint");
            privateTip = privateWork.Checkpoint().Id;
        }
        var third = store.BackupTo(backup);
        Check(third.NewBytes > 0 && third.NewBytes < third.PayloadBytes, "later backups only add new objects");
        Check(LocalBackup.List(backup).Count == 3, "incremental snapshot appends without replacing older ones");

        void CompareTree(string restoredDest, LocalBackupSnapshot snapshot)
        {
            bool present = true, content = true, times = true, attributes = true;
            foreach (var entry in snapshot.Metadata.Concat(snapshot.Files))
            {
                string original = Path.Combine(store.Root, entry.Path);
                string restored = Path.Combine(restoredDest, entry.Path);
                if (entry.Path == N($"pins/{head1.Value}.json") || entry.Path == N($"pins/{privateTip.Value}.json"))
                {
                    // A synthetic recovery pin replaces a local-only workspace binding, not an original pin.
                    var expected = entry.Path == N($"pins/{head1.Value}.json") ? head1 : privateTip;
                    present &= File.Exists(restored) && !File.Exists(original);
                    content &= File.ReadAllBytes(restored).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected));
                    times &= File.GetLastWriteTimeUtc(restored).Ticks == entry.LastWriteUtcTicks;
                    attributes &= (File.GetAttributes(restored) & Mask) == entry.Attributes;
                    continue;
                }
                if (!File.Exists(original) || !File.Exists(restored)) { present = false; continue; }
                content &= SHA256.HashData(File.ReadAllBytes(original)).AsSpan()
                    .SequenceEqual(SHA256.HashData(File.ReadAllBytes(restored)));
                times &= File.GetLastWriteTimeUtc(original).Ticks == entry.LastWriteUtcTicks &&
                    File.GetLastWriteTimeUtc(restored).Ticks == entry.LastWriteUtcTicks;
                attributes &= (File.GetAttributes(original) & Mask) == entry.Attributes &&
                    (File.GetAttributes(restored) & Mask) == entry.Attributes;
            }
            Check(present, "restore recreates every metadata and payload path");
            Check(content, "restore preserves every file content");
            Check(times, "restore preserves timestamps");
            Check(attributes, "restore preserves attributes");
        }

        var latest = LocalBackup.List(backup).Single(s => s.Id == third.SnapshotId);
        string restored3 = P("restored3");
        var restoreReport = LocalBackup.Restore(backup, third.SnapshotId, restored3);
        Check(restoreReport.SnapshotId == third.SnapshotId && Directory.Exists(restored3) &&
            restoreReport.MetadataCount == latest.Metadata.Length && restoreReport.FileCount == latest.Files.Length,
            "restore publishes a new directory");
        CompareTree(restored3, latest);
        Check(!Directory.Exists(Path.Combine(restored3, "workspaces")) ||
            !Directory.EnumerateFiles(Path.Combine(restored3, "workspaces"), "*", SearchOption.AllDirectories).Any(),
            "restore does not recreate workspace bindings");

        var restored = SnapshotStore.Open(restored3);
        Check(!Directory.EnumerateFiles(Path.Combine(restored3, "workspaces"), "*", SearchOption.AllDirectories).Any(),
            "restored store starts without workspace bindings");
        Check(restored.Head("main") == head2 && restored.Head("side") == initial, "restored store keeps branch heads");
        using (var reader = new StreamReader(restored.OpenRead(head2, "added.txt")))
            Check(reader.ReadToEnd() == "added-2", "restored store reads current payload");
        using (var stream = restored.OpenRead(head2, "fresh.bin"))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            Check(copy.ToArray().SequenceEqual(freshBytes), "restored store returns exact large payload bytes");
        }
        var originalPlan = store.PlanBackup();
        var restoredPlan = restored.PlanBackup();
        Check(originalPlan.Files.Select(f => f.Sha256).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(restoredPlan.Files.Select(f => f.Sha256).OrderBy(x => x, StringComparer.Ordinal)),
            "restored store verifies its generation manifests and payloads");
        using (var fork = restored.Fork("main", P("restored-fork")))
        {
            Check(File.ReadAllText(Path.Combine(fork.Root, "a.txt")) == "alpha-2" &&
                File.ReadAllText(Path.Combine(fork.Root, "added.txt")) == "added-2" &&
                File.ReadAllBytes(Path.Combine(fork.Root, "fresh.bin")).SequenceEqual(freshBytes),
                "restored store materializes a complete workspace");
            fork.Destroy();
        }

        restored.CollectGarbage(new() { KeepLast = 1, KeepClosedWorkspaces = false });
        using (var reader = new StreamReader(restored.OpenRead(privateTip, "private.txt")))
            Check(reader.ReadToEnd() == "unpublished checkpoint", "unpublished workspace checkpoint survives restored-store GC without a binding");
        string restored1 = P("restored1");
        LocalBackup.Restore(backup, first.SnapshotId, restored1);
        var restoredOld = SnapshotStore.Open(restored1);
        Check(restoredOld.Head("main") == head1 && restoredOld.Head("side") == initial,
            "older snapshot restores its own heads after newer backups");
        using (var reader = new StreamReader(restoredOld.OpenRead(head1, "added.txt")))
            Check(reader.ReadToEnd() == "added-1", "older snapshot keeps old content");
        Check(!Directory.EnumerateFiles(restored1, "fresh.bin", SearchOption.AllDirectories).Any(),
            "older snapshot does not gain newer payloads");

        string existing = Directory.CreateDirectory(P("existing")).FullName;
        File.WriteAllText(Path.Combine(existing, "keep.txt"), "keep");
        bool refused = false;
        try { LocalBackup.Restore(backup, first.SnapshotId, existing); }
        catch (IOException) { refused = true; }
        Check(refused && File.ReadAllText(Path.Combine(existing, "keep.txt")) == "keep",
            "restore refuses an existing destination without touching it");
        bool insideBackup = false;
        try { LocalBackup.Restore(backup, first.SnapshotId, Path.Combine(backup, "inside")); }
        catch (IOException) { insideBackup = true; }
        Check(insideBackup && !Directory.Exists(Path.Combine(backup, "inside")),
            "restore destination must be disjoint from the backup root");
        bool badId = false;
        try { LocalBackup.Verify(backup, "../snapshots/x"); }
        catch (ArgumentException) { badId = true; }
        Check(badId, "snapshot identifiers cannot traverse paths");

        // Collection verifies retained objects before removing any snapshot.
        string unhealthy = P("unhealthy");
        CopyTree(backup, unhealthy);
        Check(CorruptObjects(unhealthy) > 0, "collect tamper setup found stored objects");
        bool unhealthyRejected = false;
        try { LocalBackup.Collect(unhealthy, [first.SnapshotId]); }
        catch (Exception) { unhealthyRejected = true; }
        Check(unhealthyRejected && Directory.EnumerateFiles(Path.Combine(unhealthy, "snapshots"), "*.json").Count() == 3,
            "collection verifies every retained object before deleting any snapshot");

        var verified = LocalBackup.Verify(backup, first.SnapshotId);
        Check(verified.Objects > 0 && verified.Bytes > 0, "verification re-reads every unique object");
        var collected = LocalBackup.Collect(backup);
        Check(collected.KeptSnapshots == 3 && collected.RemovedSnapshots == 0, "collection keeps all snapshots by default");
        Check(LocalBackup.Verify(backup, first.SnapshotId).Objects == verified.Objects &&
            LocalBackup.Verify(backup, third.SnapshotId).Objects > 0, "verification still passes after collection");
        bool unknownKeep = false;
        try { LocalBackup.Collect(backup, [new string('0', 32)]); }
        catch (FileNotFoundException) { unknownKeep = true; }
        Check(unknownKeep && LocalBackup.List(backup).Count == 3, "collection rejects unknown keep snapshots before deleting");
        var pruned = LocalBackup.Collect(backup, [first.SnapshotId]);
        Check(pruned.KeptSnapshots == 1 && pruned.RemovedSnapshots == 2 &&
            LocalBackup.List(backup).Single().Id == first.SnapshotId, "collection drops superseded snapshots first");
        string prunedDest = P("restored-pruned");
        var afterPrune = LocalBackup.Restore(backup, null, prunedDest);
        Check(afterPrune.SnapshotId == first.SnapshotId && File.Exists(Path.Combine(prunedDest, "format")),
            "collection retains objects needed by the kept snapshot");
        Check(LocalBackup.Verify(backup, first.SnapshotId).Objects > 0, "kept snapshot verifies after collection");

        // Missing managed areas fail closed and are never silently initialized.
        string damagedObjects = P("damaged-objects");
        CopyTree(backup, damagedObjects);
        ReFS.DeleteDirectory(Path.Combine(damagedObjects, "objects"));
        string damagedSnapshots = P("damaged-snapshots");
        CopyTree(backup, damagedSnapshots);
        ReFS.DeleteDirectory(Path.Combine(damagedSnapshots, "snapshots"));
        string damagedManifest = Path.Combine(damagedObjects, "snapshots", first.SnapshotId + ".json");
        bool missingStoreRead = false;
        try { LocalBackup.Verify(damagedObjects, first.SnapshotId); }
        catch (IOException) { missingStoreRead = true; }
        Check(missingStoreRead && !Directory.Exists(Path.Combine(damagedObjects, "objects")) && File.Exists(damagedManifest),
            "verification refuses a missing object store without initializing it");
        bool missingStoreRestore = false;
        try { LocalBackup.Restore(damagedObjects, first.SnapshotId, P("damaged-restore")); }
        catch (IOException) { missingStoreRestore = true; }
        Check(missingStoreRestore && !Directory.Exists(Path.Combine(damagedObjects, "objects")) &&
            !Directory.Exists(P("damaged-restore")), "restore refuses a missing object store without initializing it");
        bool missingStoreCollect = false;
        try { LocalBackup.Collect(damagedObjects, [first.SnapshotId]); }
        catch (IOException) { missingStoreCollect = true; }
        Check(missingStoreCollect && !Directory.Exists(Path.Combine(damagedObjects, "objects")) && File.Exists(damagedManifest),
            "collection refuses a missing object store without deleting snapshots");
        bool missingStoreBackup = false;
        try { store.BackupTo(damagedObjects); }
        catch (IOException) { missingStoreBackup = true; }
        Check(missingStoreBackup && !Directory.Exists(Path.Combine(damagedObjects, "objects")) && File.Exists(damagedManifest),
            "backup refuses a missing object store instead of initializing a replacement");
        bool missingSnapshotsRead = false;
        try { LocalBackup.List(damagedSnapshots); }
        catch (IOException) { missingSnapshotsRead = true; }
        Check(missingSnapshotsRead && !Directory.Exists(Path.Combine(damagedSnapshots, "snapshots")),
            "reading refuses a missing snapshot directory without initializing it");
        bool missingSnapshotsBackup = false;
        try { store.BackupTo(damagedSnapshots); }
        catch (IOException) { missingSnapshotsBackup = true; }
        Check(missingSnapshotsBackup && !Directory.Exists(Path.Combine(damagedSnapshots, "snapshots")),
            "backup refuses a missing snapshot directory without initializing it");

        // Expiration markers are required Store metadata and must survive backup and restore.
        string expSource = Directory.CreateDirectory(P("exp-source")).FullName;
        File.WriteAllText(Path.Combine(expSource, "x"), "x0");
        var expStore = SnapshotStore.Open(P("exp-store"), new() { CompactEvery = 2 });
        var e0 = expStore.Initialize("main", expSource);
        GenerationId e1;
        using (var w = expStore.Fork("main", P("exp-w")))
        {
            File.WriteAllText(Path.Combine(w.Root, "x"), "x1");
            e1 = w.Checkpoint().Id;
            expStore.Publish(w, "main", e0);
            w.Destroy();
        }
        expStore.CollectGarbage(new() { KeepLast = 1 });
        var expBackup = expStore.BackupTo(P("exp-backup"));
        var expManifest = LocalBackup.List(P("exp-backup")).Single();
        Check(expManifest.Metadata.Any(e => e.Path == N("generations/" + e0.Value + "/data.reclaimed")),
            "backup exports reclamation markers");
        string expRestored = P("exp-restored");
        LocalBackup.Restore(P("exp-backup"), expBackup.SnapshotId, expRestored);
        var reopened = SnapshotStore.Open(expRestored);
        Check(reopened.Head("main") == e1 && reopened.GetRevision(e0).DataReclaimed &&
            reopened.Manifest(e1).FileCount == 1, "restored store keeps reclamation state and live head");
        using (var reader = new StreamReader(reopened.OpenRead(e1, "x")))
            Check(reader.ReadToEnd() == "x1", "restored store reads across an expired parent");

        // A legitimately open workspace must back up and restore its reachable data without leaking its
        // user-directory binding into the restored store.
        {
            string openSource = Directory.CreateDirectory(P("open-source")).FullName;
            File.WriteAllText(Path.Combine(openSource, "base.txt"), "base");
            var openStore = SnapshotStore.Open(P("open-store"), new() { CompactEvery = 2 });
            var openHead = openStore.Initialize("main", openSource);
            using var open = openStore.Fork("main", P("open-workspace"));
            File.WriteAllText(Path.Combine(open.Root, "live.txt"), "live-1");
            var local = open.Checkpoint().Id;
            string openBackup = P("open-backup");
            var openReport = openStore.BackupTo(openBackup);
            var openManifest = LocalBackup.List(openBackup).Single();
            Check(openReport.MetadataCount == openManifest.Metadata.Length &&
                openManifest.Metadata.All(e => !e.Path.StartsWith(N("workspaces/"), StringComparison.Ordinal)) &&
                !File.ReadAllText(Path.Combine(openBackup, "snapshots", openReport.SnapshotId + ".json"))
                    .Contains("open-workspace", StringComparison.OrdinalIgnoreCase),
                "open workspace binding is excluded from the backup manifest");
            Check(openManifest.Metadata.Any(e => e.Path == N("generations/" + local.Value + "/manifest.bin")) &&
                openManifest.Files.Any(e => e.Path.StartsWith(N("generations/" + local.Value + "/files/"),
                    StringComparison.Ordinal)), "open workspace checkpoint metadata and payload are preserved");
            string openRestored = P("open-restored");
            LocalBackup.Restore(openBackup, openReport.SnapshotId, openRestored);
            Check(!Directory.Exists(Path.Combine(openRestored, "workspaces")) ||
                !Directory.EnumerateFiles(Path.Combine(openRestored, "workspaces"), "*", SearchOption.AllDirectories).Any(),
                "restore does not recreate a workspace binding directory");
            var openReopened = SnapshotStore.Open(openRestored);
            Check(!Directory.EnumerateFiles(Path.Combine(openRestored, "workspaces"), "*", SearchOption.AllDirectories).Any(),
                "restored store has no bindings pointing at original user directories");
            Check(openReopened.Head("main") == openHead && openReopened.Manifest(local).FileCount == 2,
                "restored store keeps open workspace data readable");
            using (var reader = new StreamReader(openReopened.OpenRead(local, "live.txt")))
                Check(reader.ReadToEnd() == "live-1", "restored store reads the unpublished open workspace checkpoint");
            openReopened.CollectGarbage(new() { KeepClosedWorkspaces = false });
            Check(Directory.Exists(open.Root) && File.ReadAllText(Path.Combine(open.Root, "live.txt")) == "live-1",
                "restored store never touches the original open workspace directory");
        }

        // Untrusted manifests: bad identifiers, traversal, checksum/size damage and malformed data fail closed.
        string goodJson = File.ReadAllText(Path.Combine(backup, "snapshots", first.SnapshotId + ".json"));
        JsonNode good = JsonNode.Parse(goodJson)!;
        string evil = P("evil");
        CopyTree(backup, evil);
        string evilSnapshots = Path.Combine(evil, "snapshots");
        string EvilId(char c) => new(c, 32);
        void WriteEvil(char c, JsonNode node)
        {
            string id = EvilId(c);
            node["Id"] = id;
            File.WriteAllText(Path.Combine(evilSnapshots, id + ".json"), node.ToJsonString());
        }
        bool Rejects(char c, Action<string> action)
        {
            try { action(EvilId(c)); return false; }
            catch (InvalidDataException) { return true; }
        }

        var traversal = good.DeepClone().AsObject();
        var traversalEntry = traversal["Metadata"]![0]!.AsObject().DeepClone().AsObject();
        traversalEntry["Path"] = Path.Combine("..", "escaped.txt");
        traversal["Metadata"] = new JsonArray(traversalEntry);
        traversal["Files"] = new JsonArray();
        WriteEvil('1', traversal);
        string evilDest = P("evil-dest");
        bool traversalRejected = false;
        try { LocalBackup.Restore(evil, EvilId('1'), evilDest); }
        catch (InvalidDataException) { traversalRejected = true; }
        Check(traversalRejected && !Directory.Exists(evilDest) && !File.Exists(P("escaped.txt")) &&
            !Directory.EnumerateDirectories(root, ".evil-dest.restore-*").Any(),
            "manifest traversal path is rejected without creating anything");

        var outside = good.DeepClone().AsObject();
        var outsideEntry = outside["Files"]![0]!.AsObject().DeepClone().AsObject();
        outsideEntry["Path"] = "outside.bin";
        outside["Metadata"] = new JsonArray();
        outside["Files"] = new JsonArray(outsideEntry);
        WriteEvil('2', outside);
        Check(Rejects('2', id => LocalBackup.Verify(evil, id)), "payload outside the store layout is rejected");

        var slash = good.DeepClone().AsObject();
        var slashEntry = slash["Metadata"]![0]!.AsObject().DeepClone().AsObject();
        slashEntry["Path"] = Path.Combine("heads", "..", "evil.json");
        slash["Metadata"] = new JsonArray(slashEntry);
        slash["Files"] = new JsonArray();
        WriteEvil('3', slash);
        Check(Rejects('3', id => LocalBackup.Verify(evil, id)), "manifest path with alternate traversal is rejected");

        var duplicate = good.DeepClone().AsObject();
        var format = duplicate["Metadata"]!.AsArray().First(e => e!["Path"]!.GetValue<string>() == "format")!.DeepClone();
        duplicate["Metadata"] = new JsonArray(format, format.DeepClone());
        duplicate["Files"] = new JsonArray();
        WriteEvil('4', duplicate);
        Check(Rejects('4', id => LocalBackup.Verify(evil, id)), "duplicate manifest paths are rejected");

        var conflicting = good.DeepClone().AsObject();
        var firstFile = conflicting["Files"]![0]!.AsObject().DeepClone().AsObject();
        string firstPath = firstFile["Path"]!.GetValue<string>();
        string payloadPrefix = firstPath[..(firstPath.LastIndexOf(Path.DirectorySeparatorChar) + 1)];
        var secondFile = firstFile.DeepClone().AsObject();
        secondFile["Path"] = payloadPrefix + "conflict.bin";
        secondFile["Receipt"]!["Length"] = firstFile["Receipt"]!["Length"]!.GetValue<long>() + 1;
        conflicting["Metadata"] = new JsonArray();
        conflicting["Files"] = new JsonArray(firstFile, secondFile);
        WriteEvil('5', conflicting);
        Check(Rejects('5', id => LocalBackup.Verify(evil, id)), "conflicting receipts for one digest are rejected");

        var chunkConflict = good.DeepClone().AsObject();
        var chunkFirst = chunkConflict["Files"]![0]!.AsObject().DeepClone().AsObject();
        var chunkSecond = chunkFirst.DeepClone().AsObject();
        chunkSecond["Path"] = payloadPrefix + "chunk-conflict.bin";
        chunkSecond["Receipt"]!["ChunkCount"] = chunkFirst["Receipt"]!["ChunkCount"]!.GetValue<int>() + 1;
        chunkConflict["Metadata"] = new JsonArray();
        chunkConflict["Files"] = new JsonArray(chunkFirst, chunkSecond);
        WriteEvil('a', chunkConflict);
        Check(Rejects('a', id => LocalBackup.Verify(evil, id)), "duplicate digest with a different chunk count is rejected");

        var newBytesConflict = good.DeepClone().AsObject();
        var newBytesFirst = newBytesConflict["Files"]![0]!.AsObject().DeepClone().AsObject();
        var newBytesSecond = newBytesFirst.DeepClone().AsObject();
        newBytesSecond["Path"] = payloadPrefix + "bytes-conflict.bin";
        newBytesSecond["Receipt"]!["NewBytes"] = newBytesFirst["Receipt"]!["NewBytes"]!.GetValue<long>() + 1;
        newBytesConflict["Metadata"] = new JsonArray();
        newBytesConflict["Files"] = new JsonArray(newBytesFirst, newBytesSecond);
        WriteEvil('b', newBytesConflict);
        Check(Rejects('b', id => LocalBackup.Verify(evil, id)), "duplicate digest with a different receipt is rejected");

        var corruptedContent = good.DeepClone().AsObject();
        corruptedContent["StoreRoot"] = corruptedContent["StoreRoot"]!.GetValue<string>() + "-corrupt";
        WriteEvil('c', corruptedContent);
        Check(Rejects('c', id => LocalBackup.Verify(evil, id)), "manifest checksum rejects semantically corrupted content");

        string oversizedId = EvilId('d');
        using (var oversized = new FileStream(Path.Combine(evilSnapshots, oversizedId + ".json"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None))
            oversized.SetLength(LocalBackup.MaxManifestBytes + 1);
        Check(Rejects('d', id => LocalBackup.Verify(evil, id)), "oversized manifests are rejected");

        var badReceipt = good.DeepClone().AsObject();
        var badReceiptEntry = badReceipt["Metadata"]![0]!.AsObject().DeepClone().AsObject();
        badReceiptEntry["Receipt"]!["Sha256"] = new string('A', 63);
        badReceipt["Metadata"] = new JsonArray(badReceiptEntry);
        badReceipt["Files"] = new JsonArray();
        WriteEvil('6', badReceipt);
        Check(Rejects('6', id => LocalBackup.Verify(evil, id)), "malformed digests are rejected");

        var lowerReceipt = good.DeepClone().AsObject();
        string emptyDigest = Convert.ToHexString(SHA256.HashData([]));
        var lowerEntry = lowerReceipt["Files"]!.AsArray()
            .First(e => e!["Receipt"]!["Sha256"]!.GetValue<string>() == emptyDigest)!.AsObject().DeepClone().AsObject();
        lowerEntry["Receipt"]!["Sha256"] = emptyDigest.ToLowerInvariant();
        lowerReceipt["Metadata"] = new JsonArray();
        lowerReceipt["Files"] = new JsonArray(lowerEntry);
        WriteEvil('7', lowerReceipt);
        Check(Rejects('7', id => LocalBackup.Verify(evil, id)), "lowercase receipt digests are rejected");

        if (OperatingSystem.IsWindows())
        {
            var reserved = good.DeepClone().AsObject();
            var reservedEntry = reserved["Files"]![0]!.AsObject().DeepClone().AsObject();
            reservedEntry["Path"] = payloadPrefix + "CON";
            reserved["Metadata"] = new JsonArray();
            reserved["Files"] = new JsonArray(reservedEntry);
            WriteEvil('8', reserved);
            Check(Rejects('8', id => LocalBackup.Verify(evil, id)), "Windows device names are rejected in manifest paths");
        }

        var binding = good.DeepClone().AsObject();
        var bindingEntry = binding["Metadata"]![0]!.AsObject().DeepClone().AsObject();
        bindingEntry["Path"] = N("workspaces/" + new string('A', 64) + ".json");
        binding["Metadata"] = new JsonArray(bindingEntry);
        binding["Files"] = new JsonArray();
        WriteEvil('e', binding);
        Check(Rejects('e', id => LocalBackup.Verify(evil, id)), "manifests with workspace bindings are rejected");

        string malformed = EvilId('9');
        File.WriteAllText(Path.Combine(evilSnapshots, malformed + ".json"), "{ not json");
        Check(Rejects('9', id => LocalBackup.Verify(evil, id)), "malformed manifests are rejected");
        bool missingId = false;
        try { LocalBackup.Verify(evil, new string('f', 32)); }
        catch (FileNotFoundException) { missingId = true; }
        Check(missingId, "unknown snapshot identifiers fail with not-found");

        if (OperatingSystem.IsWindows())
        {
            string host = Directory.CreateDirectory(P("link-host")).FullName;
            string linkTarget = Directory.CreateDirectory(P("link-target")).FullName;
            var declared = SharedDependencies.Declare(SharedDependencies.ReadOnly("link", linkTarget));
            using var mount = declared.Mount(host, "link");
            string linkRoot = Path.Combine(host, "link");
            bool backupRejected = false;
            try { store.BackupTo(Path.Combine(linkRoot, "backup")); }
            catch (IOException) { backupRejected = true; }
            Check(backupRejected && !Directory.Exists(Path.Combine(linkTarget, "backup")),
                "backup refuses a backup root through a junction");
            bool restoreRejected = false;
            try { LocalBackup.Restore(backup, first.SnapshotId, Path.Combine(linkRoot, "restore")); }
            catch (IOException) { restoreRejected = true; }
            Check(restoreRejected && !Directory.Exists(Path.Combine(linkTarget, "restore")),
                "restore refuses a destination through a junction");
        }

        // Corrupted stored objects must fail verification and restore, leaving no destination behind.
        string tampered = P("tampered");
        CopyTree(backup, tampered);
        Check(CorruptObjects(tampered) > 0, "tamper setup found stored objects");
        bool verifyRejected = false;
        try { LocalBackup.Verify(tampered, first.SnapshotId); }
        catch (Exception) { verifyRejected = true; }
        Check(verifyRejected, "verification rejects corrupted object bytes");
        string tamperedDest = P("tampered-restore");
        bool tamperedRejected = false;
        try { LocalBackup.Restore(tampered, first.SnapshotId, tamperedDest); }
        catch (Exception) { tamperedRejected = true; }
        Check(tamperedRejected && !Directory.Exists(tamperedDest) &&
            !Directory.EnumerateDirectories(root, ".tampered-restore.restore-*").Any(),
            "restore rejects corrupted objects without creating a destination");
    }
}
