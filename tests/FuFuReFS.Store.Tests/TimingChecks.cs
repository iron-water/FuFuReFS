using FuFuReFS;
using FuFuReFS.Store;

internal static class TimingChecks
{
    public static void Run(string root, bool native)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        int block = native ? checked((int)ReFS.Probe(source).ClusterBytes) : 4096;
        File.WriteAllBytes(Path.Combine(source, "block"), new byte[block + 7]);
        File.WriteAllBytes(Path.Combine(source, "small"), [1, 2, 3]);
        var store = SnapshotStore.Open(Path.Combine(root, "db"), new()
        {
            CollectTimings = true,
            ReadIndexCacheEntries = 0, // Exercise four independent full loads. Cache hits have separate checks.
            CloneOptions = new() { Mode = native ? CloneMode.RequireBlockClone : CloneMode.PhysicalCopy }
        });
        var id = store.Initialize("main", source);
        var init = store.TakeTimings().ToDictionary(t => t.Phase);
        Check(init[StorePhase.Scan].HashedBytes == block + 10 && init[StorePhase.Save].HashedBytes == block + 10,
            "scan and staged payload verification are separate");
        Check(init[StorePhase.PublishManifest].Calls == 1 && store.TakeTimings().Count == 0, "drain once");
        using var ws = store.Fork("main", Path.Combine(root, "work"));
        var fork = store.TakeTimings().ToDictionary(t => t.Phase);
        Check(fork[StorePhase.ReserveCopies].Calls == 1 && fork[StorePhase.CopyFiles].Calls == 1 &&
            fork[StorePhase.CopyFiles].WallTime <= fork[StorePhase.Apply].WallTime, "nested fork measurements");
        foreach (var phase in new[] { init[StorePhase.Save], fork[StorePhase.Apply] })
        {
            Check(phase.ClonedBytes == (native ? block : 0) && phase.CopiedBytes == (native ? 10 : block + 10),
                "aligned ranges and physical tails");
            Check(phase.ParallelWorkerTime >= phase.HashTime + phase.CopyTime, "worker time contains parallel file work");
        }
        File.WriteAllBytes(Path.Combine(ws.Root, "small"), [3, 2, 1]);
        var checkpoint = ws.Checkpoint();
        var captured = store.TakeTimings().ToDictionary(t => t.Phase);
        var scan = captured[StorePhase.Scan];
        Check(scan.HashedBytes == (checkpoint.Incremental ? 3 : block + 10) && captured[StorePhase.Save].HashedBytes == 3,
            "only changed content is rehashed in staging");
        Check(scan.FallbackCount == (checkpoint.Incremental ? 0 : 1) && scan.LastFallbackReason == checkpoint.FallbackReason, "scan fallback");
        if (native) Check(fork[StorePhase.BindFork] is { JournalRecords: > 0, FallbackCount: 0 } && checkpoint.Incremental,
            "native fork journal: " + fork[StorePhase.BindFork].LastFallbackReason);
        File.AppendAllText(Path.Combine(ws.Root, "small"), "!");
        var next = ws.Checkpoint();
        var rescan = store.TakeTimings().Single(t => t.Phase == StorePhase.Scan);
        Check(rescan.JournalRecords == next.JournalRecords && rescan.LastFallbackReason == next.FallbackReason &&
              rescan.HashedBytes == (next.Incremental ? 4 : block + 11), "journal and fallback accounting");
        Parallel.For(0, 4, _ => { using var file = store.OpenRead(id, "small"); Check(file.ReadByte() == 1, "seed"); });
        Check(store.TakeTimings().Single(t => t.Phase == StorePhase.LoadIndex).Calls == 4, "concurrent loads");
        var unmeasured = SnapshotStore.Open(store.Root);
        Check(unmeasured.Manifest(id).FileCount == 2 && unmeasured.TakeTimings().Count == 0, "off by default");
        Console.WriteLine("PASS Store phase timings and byte accounting");
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Store timings: " + label);
    }
}
