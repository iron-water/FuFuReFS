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
        // PhysicalCopy (no --refs) copies every byte on every volume. On a clone-capable volume the store
        // follows the platform clone path: Windows ReFS duplicates complete aligned ranges and copies the
        // tail, Linux FICLONE and macOS clonefile share the whole inode including the tail. The 3-byte file
        // stays below the clone threshold either way and is copied bytewise.
        var volume = native ? CloneVolume.Probe(root) : default(CloneVolume);
        if (native) Check(volume.Native, "expected a clone-capable volume");
        var big = volume.Expect(block + 7);
        var small = volume.Expect(3);
        long expectedCloned = big.Cloned + small.Cloned, expectedCopied = big.Copied + small.Copied;
        foreach (var phase in new[] { init[StorePhase.Save], fork[StorePhase.Apply] })
        {
            Check(phase.ClonedBytes == expectedCloned && phase.CopiedBytes == expectedCopied,
                $"clone and copy accounting (native={native}, whole file={volume.WholeFile}): {phase}");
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

/// <summary>
/// How this volume splits the bytes of one copied file, measured by an independent clone in a scratch
/// directory instead of assuming a platform default. Windows ReFS duplicates block-aligned ranges and
/// copies the tail; Linux FICLONE and macOS clonefile share the whole inode; every other volume, and a
/// clone the volume refuses, copies every byte. Shared by the batch capture checks.
/// </summary>
internal readonly record struct CloneVolume(bool Native, bool WholeFile, long Cluster)
{
    internal static CloneVolume Probe(string directory)
    {
        var caps = ReFS.Probe(directory);
        if (!caps.SupportsBlockCloning || caps.ClusterBytes == 0) return default;
        // The destination must share the source volume, so the probe lives inside the caller's directory.
        string scratch = Path.Combine(directory, "clone-volume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            long length = checked((long)caps.ClusterBytes + 7);
            string source = Path.Combine(scratch, "source"), destination = Path.Combine(scratch, "copy");
            File.WriteAllBytes(source, new byte[length]);
            CloneReport report;
            try { report = ReFS.CloneFile(source, destination, new CloneOptions { Mode = CloneMode.RequireBlockClone }); }
            catch (Exception e) when (e is NotSupportedException or IOException or UnauthorizedAccessException) { return default; }
            bool blockwise = report.ClonedBytes == caps.ClusterBytes && report.CopiedBytes == 7;
            bool wholeFile = report.ClonedBytes == length && report.CopiedBytes == 0;
            if (report.Files != 1 || report.ClonedBytes + report.CopiedBytes != length || (!blockwise && !wholeFile))
                throw new InvalidOperationException($"Unexpected clone split on {caps.FileSystem}: {report}");
            return new(true, wholeFile, caps.ClusterBytes);
        }
        finally { ReFS.DeleteDirectory(scratch); }
    }

    // SnapshotStore clones a file at or above max(cluster, SmallFileBytes) and copies smaller or empty ones.
    internal (long Cloned, long Copied) Expect(long length, long smallFileBytes = 0)
    {
        if (!Native || length <= 0 || length < Math.Max(Cluster, smallFileBytes)) return (0, length);
        if (WholeFile) return (length, 0);
        long aligned = length - length % Cluster;
        return (aligned, length - aligned);
    }
}
