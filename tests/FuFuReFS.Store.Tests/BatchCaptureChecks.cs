using System.Security.Cryptography;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>Eighty files over deep directories captured by one physical worker and by four Auto workers, then verified again after reopening.</summary>
internal static class BatchCaptureChecks
{
    private readonly record struct Sample(string Path, byte[] Bytes, bool ReadOnly, DateTime Mtime);

    internal static void Run(string root, bool native)
    {
        string caseRoot = Directory.CreateDirectory(Path.Combine(root, "batch-capture")).FullName;
        string source = Path.Combine(caseRoot, "source");
        var samples = Fixture(source);
        long total = samples.Sum(s => (long)s.Bytes.Length);
        // One independent clone in a scratch directory on this volume decides what an Auto store can
        // report: Windows ReFS duplicates aligned ranges and copies the tail, Linux FICLONE and macOS
        // clonefile share the whole file, any other volume copies every byte. Files at or above the clone
        // threshold clone; smaller and empty files are copied bytewise on every platform.
        var volume = CloneVolume.Probe(caseRoot);
        if (native) Check(volume.Native, "expected a clone-capable volume");
        long autoCloned = 0, autoCopied = 0;
        foreach (var sample in samples)
        {
            var part = volume.Expect(sample.Bytes.Length);
            autoCloned += part.Cloned;
            autoCopied += part.Copied;
        }
        Check(autoCloned + autoCopied == total, "clone and copy split covers every fixture byte");
        var serialProbe = new PolicyProbe();
        var autoProbe = new PolicyProbe();
        var serial = SnapshotStore.Open(Path.Combine(caseRoot, "serial"), Options(1, CloneMode.PhysicalCopy, serialProbe.Invoke));
        var auto = SnapshotStore.Open(Path.Combine(caseRoot, "auto"), Options(4, CloneMode.Auto, autoProbe.Invoke));

        var serialSeed = serial.Initialize("main", source);
        var serialInit = Phases(serial);
        var autoSeed = auto.Initialize("main", source);
        var autoInit = Phases(auto);
        var live = ReFS.CaptureManifest(source, hashContents: true);
        Check(samples.Length == 80 && live.FileCount == 80 && live.LogicalBytes == total, "fixture holds eighty files");
        var physical = serialInit[StorePhase.Save];
        var automatic = autoInit[StorePhase.Save];
        Check(serialInit[StorePhase.Scan].HashedBytes == total && physical.HashedBytes == total &&
            physical.ClonedBytes == 0 && physical.CopiedBytes == total, "physical scan and staged verification");
        Check(autoInit[StorePhase.Scan].HashedBytes == total && automatic.HashedBytes == total &&
            automatic.ClonedBytes == autoCloned && automatic.CopiedBytes == autoCopied &&
            automatic.ClonedBytes + automatic.CopiedBytes == total,
            $"four Auto workers account for every byte (whole file={volume.WholeFile}): {automatic}");
        Check(autoInit[StorePhase.Scan].ParallelWorkerTime >= autoInit[StorePhase.Scan].HashTime &&
            autoInit[StorePhase.Scan].ParallelWorkerTime > TimeSpan.Zero, "hash worker timings are reduced once");
        var serialTree = serial.Manifest(serialSeed);
        var autoTree = auto.Manifest(autoSeed);
        Check(serialTree.FileCount == 80 && serialTree.Compare(live).Count == 0 && autoTree.Compare(live).Count == 0 &&
            autoTree.RootHash == serialTree.RootHash, "both generations equal the live tree and each other");
        Check(!serialProbe.Overlapped && !autoProbe.Overlapped && serialProbe.Calls >= 80 && autoProbe.Calls >= 80, "policy callbacks stay serial under four workers");

        using var serialWork = serial.Fork("main", Path.Combine(caseRoot, "serial-work"));
        using var autoWork = auto.Fork("main", Path.Combine(caseRoot, "auto-work"));
        serial.TakeTimings();
        auto.TakeTimings();
        long[] stagedFiles = Edit(serialWork.Root);
        Check(stagedFiles.AsSpan().SequenceEqual(Edit(autoWork.Root)), "both workspaces receive the same edits");
        long staged = stagedFiles.Sum(), stagedCloned = 0, stagedCopied = 0;
        foreach (var length in stagedFiles)
        {
            var part = volume.Expect(length);
            stagedCloned += part.Cloned;
            stagedCopied += part.Copied;
        }
        var serialStep = serialWork.Checkpoint();
        var serialPhases = Phases(serial);
        var autoStep = autoWork.Checkpoint();
        var autoPhases = Phases(auto);
        var serialNow = ReFS.CaptureManifest(serialWork.Root, hashContents: true);
        var autoNow = ReFS.CaptureManifest(autoWork.Root, hashContents: true);
        Check(serialStep.ChangedPaths == 3 && autoStep.ChangedPaths == 3 &&
            serialPhases[StorePhase.Scan].HashedBytes == (serialStep.Incremental ? staged : serialNow.LogicalBytes) &&
            autoPhases[StorePhase.Scan].HashedBytes == (autoStep.Incremental ? staged : autoNow.LogicalBytes),
            "both scans rehash only the changed payload when a journal exists");
        var serialSave = serialPhases[StorePhase.Save];
        var autoSave = autoPhases[StorePhase.Save];
        Check(serialSave.ClonedBytes == 0 && serialSave.CopiedBytes == staged && autoSave.ClonedBytes == stagedCloned &&
            autoSave.CopiedBytes == stagedCopied && serialSave.HashedBytes == staged && autoSave.HashedBytes == staged,
            $"both checkpoints stage and verify changed payload (whole file={volume.WholeFile}): {autoSave}");
        Check((serialStep.Incremental || serialStep.ScannedDirectories == live.DirectoryCount + 1) &&
            (autoStep.Incremental || autoStep.ScannedDirectories == live.DirectoryCount + 1), "full scans include every directory");
        var serialStepTree = serial.Manifest(serialStep.Id);
        var autoStepTree = auto.Manifest(autoStep.Id);
        Check(serialStepTree.Compare(serialNow).Count == 0 && autoStepTree.Compare(autoNow).Count == 0 &&
            autoStepTree.RootHash == serialStepTree.RootHash, "both checkpoints equal a live scan of their workspace");

        var reopened = SnapshotStore.Open(auto.Root);
        var stored = reopened.Manifest(autoSeed);
        using var verify = reopened.Fork(autoSeed, Path.Combine(caseRoot, "verify"));
        foreach (var sample in samples)
        {
            var entry = stored.GetEntry(sample.Path) ?? throw new InvalidOperationException("Missing stored file: " + sample.Path);
            using var bytes = reopened.OpenRead(autoSeed, sample.Path);
            using var copy = new MemoryStream();
            bytes.CopyTo(copy);
            string restored = Path.Combine(verify.Root, entry.RelativePath);
            Check(entry.Sha256 == Convert.ToHexString(SHA256.HashData(sample.Bytes)) && copy.ToArray().AsSpan().SequenceEqual(sample.Bytes) &&
                File.GetAttributes(restored).HasFlag(FileAttributes.ReadOnly) == sample.ReadOnly &&
                File.GetLastWriteTimeUtc(restored) == sample.Mtime, "reopened bytes, hash, flags and mtime of " + sample.Path);
        }
        var tail = Directory.CreateDirectory(Path.Combine(caseRoot, "tail")).FullName;
        byte[] block = new byte[1 << 20];
        for (int n = 0; n < 2; n++)
        {
            block[^1] = (byte)n;
            File.WriteAllBytes(Path.Combine(tail, $"file{n}"), block);
        }
        auto.TakeTimings();
        var pair = auto.Initialize("tail", tail);
        var measured = Phases(auto);
        Check(measured[StorePhase.Scan].ParallelWorkerTime > TimeSpan.Zero &&
            measured[StorePhase.Scan].HashedBytes == 2L * block.Length && measured[StorePhase.Save].HashedBytes == 2L * block.Length &&
            auto.Manifest(pair).RootHash == ReFS.CaptureManifest(tail, true).RootHash, "two large files parallelize and verify both copies");
        Console.WriteLine("PASS batch capture of eighty files across serial and parallel stores");
        if (native) CrossVolume(caseRoot);
    }

    private static void CrossVolume(string root)
    {
        var other = Directory.CreateTempSubdirectory("ff-cross-volume-");
        try
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(ReFS.Probe(other.FullName).VolumeId, ReFS.Probe(root).VolumeId))
            {
                Console.WriteLine("SKIP Store cross-volume check (temporary directory is on the same volume)");
                return;
            }
            var bytes = new byte[checked((int)ReFS.Probe(root).ClusterBytes + 5)];
            bytes[^1] = 14;
            File.WriteAllBytes(Path.Combine(other.FullName, "file"), bytes);
            string db = Path.Combine(root, "cross");
            var strict = SnapshotStore.Open(db, new() { CloneOptions = new() { Mode = CloneMode.RequireBlockClone } });
            try { strict.Initialize("main", other.FullName); throw new Exception("Strict cross-volume clone succeeded"); }
            catch (NotSupportedException) { }
            Check(!strict.TryHead("main", out _) && !Directory.EnumerateFileSystemEntries(Path.Combine(db, "generations")).Any(),
                "strict failure leaves no branch or partial generation");
            var auto = SnapshotStore.Open(db, new() { CollectTimings = true });
            var id = auto.Initialize("main", other.FullName);
            var save = Phases(auto)[StorePhase.Save];
            Check(save.ClonedBytes == 0 && save.CopiedBytes == bytes.Length && save.HashedBytes == bytes.Length &&
                auto.Manifest(id).RootHash == ReFS.CaptureManifest(other.FullName, true).RootHash, "physical cross-volume fallback");
            Console.WriteLine("PASS Store cross-volume fallback and strict rejection");
        }
        finally { ReFS.DeleteDirectory(other.FullName); }
    }

    // Empty, small, deep, bulk and non-cluster-aligned files with distinct mtimes and read-only marks.
    private static Sample[] Fixture(string source)
    {
        var samples = new List<Sample>();
        void Add(string relative, int length, bool readOnly)
        {
            string full = Path.Combine(source, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = (byte)(relative.Length * 31 + i * 7);
            File.WriteAllBytes(full, bytes);
            var stamp = new DateTime(2024, 5, 1, 6, 0, 0, DateTimeKind.Utc).AddMinutes(samples.Count);
            File.SetLastWriteTimeUtc(full, stamp);
            if (readOnly) File.SetAttributes(full, File.GetAttributes(full) | FileAttributes.ReadOnly);
            samples.Add(new(relative, bytes, readOnly, stamp));
        }
        for (int i = 0; i < 3; i++) Add($"empty/e{i}.bin", 0, i == 1);
        for (int i = 0; i < 30; i++) Add($"small/s{i:D2}.txt", 1 + i * 3, i % 9 == 0);
        for (int i = 0; i < 20; i++) Add($"deep/a/b/c/d/e/f/g/h/d{i:D2}.bin", 512 + i, i % 7 == 0);
        for (int i = 0; i < 24; i++) Add($"bulk/b{i:D2}.dat", 2048 + i * 61, i % 11 == 0);
        int cluster = (int)Math.Max(4096u, ReFS.Probe(source).ClusterBytes);
        for (int i = 0; i < 3; i++) Add($"large/l{i}.bin", cluster * (i + 2) + 7 * (i + 1), false);
        return samples.ToArray();
    }

    // The same three changes everywhere: one edited file, one addition and one deletion.
    // Returns the lengths of the two files the checkpoint has to stage.
    private static long[] Edit(string root)
    {
        var replacement = new byte[97];
        Array.Fill(replacement, (byte)0x5a);
        string changed = Path.Combine(root, "small", "s01.txt"), added = Path.Combine(root, "small", "new.txt");
        File.WriteAllBytes(changed, replacement);
        File.WriteAllBytes(added, "added"u8);
        var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(changed, stamp);
        File.SetLastWriteTimeUtc(added, stamp);
        File.Delete(Path.Combine(root, "bulk", "b01.dat"));
        return [replacement.Length, "added"u8.Length];
    }

    private static StoreOptions Options(int parallelism, CloneMode mode, Func<string, EntryPolicy> policy) =>
        new() { CollectTimings = true, Policy = policy,
            CloneOptions = new() { Mode = mode, MaxParallelism = parallelism, CopyBufferBytes = 4096 } };

    private static Dictionary<StorePhase, StorePhaseTiming> Phases(SnapshotStore store) => store.TakeTimings().ToDictionary(t => t.Phase);

    private sealed class PolicyProbe
    {
        private int calls, busy;
        internal int Calls => Volatile.Read(ref calls);
        internal bool Overlapped { get; private set; }
        internal EntryPolicy Invoke(string path)
        {
            Interlocked.Increment(ref calls);
            if (Interlocked.Increment(ref busy) != 1) Overlapped = true;
            Interlocked.Decrement(ref busy);
            return EntryPolicy.Track;
        }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("BatchCaptureChecks: " + label);
    }
}
