using FuFuReFS;
using FuFuReFS.Store;

internal static class SmallFileChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Shared small files: " + label);
        Console.WriteLine("PASS shared small files: " + label);
    }

    internal static void Run(string root, bool native)
    {
        string db = Path.Combine(root, "db"), work = Path.Combine(root, "work");
        var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        foreach (var bad in new StoreOptions[] { new() { SharedSmallFileEntries = -1 },
            new() { SharedSmallFileReadBytes = -1 }, new() { JournalScanLimit = 0 } })
        {
            try { SnapshotStore.Open(db, bad); throw new Exception("Invalid budget accepted"); }
            catch (ArgumentOutOfRangeException) { }
        }
        Check(!Directory.Exists(db), "bad budgets fail before opening store");
        var options = new StoreOptions { SharedSmallFileEntries = 64, CollectTimings = true, CompactEvery = 2 };
        var store = SnapshotStore.Open(db, options);
        foreach (string suffix in new[] { "1", "2" })
        {
            File.WriteAllText(Path.Combine(first, "same" + suffix), "one");
            File.WriteAllBytes(Path.Combine(first, "empty" + suffix), []);
            File.WriteAllBytes(Path.Combine(first, "small" + suffix), new byte[4095]);
            File.WriteAllBytes(Path.Combine(first, "block" + suffix), new byte[4096]);
            File.WriteAllText(Path.Combine(second, "other" + suffix), "one");
        }
        File.SetLastWriteTimeUtc(Path.Combine(second, "other1"), new DateTime(2024, 1, 1, 1, 1, 1, DateTimeKind.Utc));
        var id = store.Initialize("a", first);
        var tip = store.Initialize("b", second);
        string[] Payloads(GenerationId owner)
        {
            var path = Path.Combine(db, "generations", owner.Value, "files");
            return Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories) : [];
        }
        Check(Payloads(id).Length == 5 && Payloads(tip).Length == 0, "one payload per sub-cluster digest; 4096-byte files stay independent");
        var backup = store.PlanBackup();
        Check(backup.Files.Count == 4 && backup.Files.Single(x => x.Bytes == 3).RestorePaths.Count == 1,
            "backup tracks physical owners, not every alias");
        using (var a = store.Fork(id, work))
        {
            Check(ReFS.CaptureManifest(work, true).RootHash == ReFS.CaptureManifest(first, true).RootHash, "empty, tail and exact cluster contents");
            a.Destroy();
        }
        using (var a = store.Fork(tip, work))
        using (var b = store.Fork(tip, Path.Combine(root, "peer")))
        {
            Check(ReFS.CaptureManifest(work, true).RootHash == ReFS.CaptureManifest(second, true).RootHash, "aliases keep per-path timestamps");
            File.WriteAllText(Path.Combine(work, "other1"), "two");
            Check(File.ReadAllText(Path.Combine(work, "other2")) == "one" && File.ReadAllText(Path.Combine(b.Root, "other1")) == "one",
                "no hard links within a fork or between workspaces");
            var change = a.Checkpoint();
            File.WriteAllText(Path.Combine(b.Root, "other2"), "two");
            var match = b.Checkpoint();
            Check(change.SharedFiles == 0 && match.SharedFiles == 1 && Payloads(match.Id).Length == 0,
                "independent workspace checkpoints share a new verified payload");
            Check(store.Publish(b, "b", tip).Published, "publish alias");
            tip = match.Id;
            a.Destroy();
            b.Destroy();
        }
        Check(store.DeleteBranch("a", id), "retire original owner generation");
        store.CollectGarbage(new() { CurrentOnly = true });
        var reopened = SnapshotStore.Open(db); // no catalog, ordinary v2 readers must still work
        using (var resumed = reopened.Fork("b", work))
        {
            Check(File.ReadAllText(Path.Combine(work, "other1")) == "one" && File.ReadAllText(Path.Combine(work, "other2")) == "two" &&
                ReFS.CaptureManifest(work, true).RootHash == reopened.Manifest(tip).RootHash,
                "GC preserves owners after manifest truncation, reopened without sharing enabled");
            if (native) Check(resumed.Checkpoint() is { HashedFiles: 0, Incremental: true }, "rebound IDs remain journal incremental");
            resumed.Destroy();
        }
        Check(store.DeleteBranch("b", tip), "retire last references");
        store.CollectGarbage(new() { CurrentOnly = true });
        Check(Payloads(id).Length == 0, "catalog does not pin retired data");
        var reborn = store.Initialize("again", second);
        Check(Payloads(reborn).Length == 1, "collected owner hint is only a miss");
        var pathToOwner = Payloads(reborn).Single();
        File.SetAttributes(pathToOwner, FileAttributes.Normal);
        File.WriteAllText(pathToOwner, "bad");
        File.SetAttributes(pathToOwner, FileAttributes.ReadOnly);
        if (OperatingSystem.IsWindows())
        {
            try { using var bad = store.Fork(reborn, work); throw new Exception("Reused a corrupt reader"); }
            catch (Exception e) when (e is InvalidDataException or AggregateException)
            {
                if (e is AggregateException errors && !errors.Flatten().InnerExceptions.All(x => x is InvalidDataException)) throw;
            }
            Check(!Directory.Exists(work), "shared reader rejects same-size corruption and cleans the failed fork");
        }
        var repaired = store.Initialize("fresh", second);
        Check(Payloads(repaired).Length == 1 && File.ReadAllText(Payloads(repaired).Single()) == "one", "same-size corrupt hint cannot poison new content");
        var limited = SnapshotStore.Open(db, options with { SharedSmallFileReadBytes = 1, SharedSmallFileEntries = 1 });
        using var last = limited.Fork(repaired, work);
        Check(ReFS.CaptureManifest(work, true).RootHash == limited.Manifest(repaired).RootHash &&
            limited.TakeTimings().Single(t => t.Phase == StorePhase.Apply).HashedBytes == 0, "insufficient read budget takes ordinary copy");
        last.Destroy();
        Check(!File.Exists(Path.Combine(db, "locks", "small-owners.bin")), "sharing alone does not persist hints");
        db = Path.Combine(root, "persistent");
        store = SnapshotStore.Open(db);
        var durable = options with { PersistSmallFileHints = true, SharedSmallFileEntries = 1 };
        string catalog = Path.Combine(db, "locks", "small-owners.bin");
        var firstHint = SnapshotStore.Open(db, durable).Initialize("persist", second);
        string original = Payloads(firstHint).Single();
        var hit = SnapshotStore.Open(db, durable).Initialize("reopen", second);
        Check(Payloads(hit).Length == 0 && File.Exists(catalog), "new instance shares an existing verified owner");
        Check(!store.PlanBackup().Metadata.Contains(catalog), "disposable hints are excluded from backup metadata");
        var oldHints = File.ReadAllBytes(catalog);
        var broken = oldHints.ToArray();
        broken[^1] ^= 1;
        File.WriteAllBytes(catalog, broken);
        var fresh = SnapshotStore.Open(db, durable).Initialize("damaged-catalog", second);
        Check(Payloads(fresh).Length == 1, "catalog checksum mismatch is a miss");
        File.WriteAllBytes(catalog, oldHints);
        File.SetAttributes(original, FileAttributes.Normal);
        File.WriteAllText(original, "bad");
        File.SetAttributes(original, FileAttributes.ReadOnly);
        var recovered = SnapshotStore.Open(db, durable).Initialize("damaged-owner", second);
        Check(Payloads(recovered).Length == 1, "persisted owner still requires a complete readback");
        // A stale on-disk hint cannot pin the old payload or cause a dangling alias after GC.
        Check(store.DeleteBranch("persist", firstHint) && store.DeleteBranch("reopen", hit), "retire persisted owner");
        File.WriteAllBytes(catalog, oldHints);
        store.CollectGarbage(new() { CurrentOnly = true });
        Check(!File.Exists(original) && Payloads(SnapshotStore.Open(db, durable).Initialize("after-gc", second)).Length == 1,
            "stale persisted hints fall back after GC");
        var tiny = SnapshotStore.Open(db, durable);
        string Only(string text)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, text)).FullName;
            File.WriteAllText(Path.Combine(folder, "名稱"), text);
            return folder;
        }
        tiny.Initialize("alpha", Only("alpha"));
        string beta = Only("beta");
        tiny.Initialize("beta", beta);
        Check(Payloads(SnapshotStore.Open(db, durable).Initialize("beta2", beta)).Length == 0,
            "bounded catalog admits a later digest and preserves Unicode paths");
    }
}
