using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FuFuReFS;
using Microsoft.Win32.SafeHandles;

internal static class RefsAdvancedChecks
{
    internal static void RunPortable(DirectoryInfo root)
    {
        // Sparse physical copy preservation on Windows (NTFS/ReFS physical fallback) + basic dedup DryRun.
        if (OperatingSystem.IsWindows())
        {
            SparsePhysicalCopy(root.CreateSubdirectory("sparse-physical"));
            StrongUsnChecks(root.CreateSubdirectory("strong-usn-portable"), requireActiveJournal: false);
        }
        else
        {
            string probeFile = Path.Combine(root.FullName, "nonwin.txt");
            File.WriteAllText(probeFile, "hello");
            Check(ReFS.TryReadFileVersion(probeFile) is null && ReFS.TryEstablishFileVersion(probeFile) is null,
                "Strong USN cleanly returns null on non-Windows");
            if (OperatingSystem.IsLinux())
            {
                var caps = ReFS.Probe(root.FullName);
                if (caps.SupportsBlockCloning)
                    DeduplicateNativeChecks(root.CreateSubdirectory("dedupe-linux"), caps);
            }
        }
        DryRunDedupeChecks(root.CreateSubdirectory("dedupe-dry"));
    }

    internal static void RunNative(DirectoryInfo refsRoot, DirectoryInfo otherRoot, VolumeCapabilities caps)
    {
        if (OperatingSystem.IsWindows())
        {
            IntegritySyncRecovery(refsRoot.CreateSubdirectory("integrity-sync"), caps);
            AtomicAndFlushCloneOptions(refsRoot.CreateSubdirectory("clone-opts"), caps);
            StrongUsnChecks(refsRoot.CreateSubdirectory("strong-usn-refs"), requireActiveJournal: true);
            SharedExtentsAndZeroReadSync(refsRoot.CreateSubdirectory("shared-extents"), caps);
            SparsePhysicalCopy(refsRoot.CreateSubdirectory("sparse-refs"), otherRoot.CreateSubdirectory("sparse-cross"));
            DeduplicateNativeChecks(refsRoot.CreateSubdirectory("dedupe-refs"), caps);
        }
        else if (OperatingSystem.IsLinux())
        {
            DeduplicateNativeChecks(refsRoot.CreateSubdirectory("dedupe-linux"), caps);
        }
    }

    private static void IntegritySyncRecovery(DirectoryInfo dir, VolumeCapabilities caps)
    {
        string src = Path.Combine(dir.FullName, "crc_src.bin");
        string dst = Path.Combine(dir.FullName, "crc_dst.bin");
        byte[] data = new byte[checked((int)caps.ClusterBytes * 3 + 17)];
        new Random(301).NextBytes(data);

        using (var h = CreateFileW(src, 0xC0000000u, 7, 0, 1, 0x80, 0))
        {
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var set = new IntegritySet { ChecksumAlgorithm = 2 /* CRC64 */, Reserved = 0, Flags = 0 };
            bool enabled = DeviceIoControlIntegrity(h, 0x0009C280, ref set, Marshal.SizeOf<IntegritySet>(), 0, 0, out _, 0);
            RandomAccess.Write(h, data, 0);
            if (!enabled)
            {
                Console.WriteLine("SKIP integrity stream sync check (volume rejected FSCTL_SET_INTEGRITY_INFORMATION)");
                return;
            }
        }

        // Source has integrity enabled, destination directory does not -> lazy recovery must succeed even under RequireBlockClone.
        var strict = new CloneOptions { Mode = CloneMode.RequireBlockClone };
        var report = ReFS.CloneFile(src, dst, strict);
        Check(report.UsedBlockCloning && report.ClonedBytes == 3L * caps.ClusterBytes && report.CopiedBytes == 17 &&
              File.ReadAllBytes(dst).SequenceEqual(data),
            "lazy ReFS integrity stream sync recovers RequireBlockClone across mismatched integrity settings");

        // Mutating clone stays CoW-isolated from integrity-enabled source.
        using (var w = File.OpenWrite(dst)) w.WriteByte((byte)~data[0]);
        Check(File.ReadAllBytes(src).SequenceEqual(data), "integrity-recovered clone preserves CoW isolation");
    }

    private static void AtomicAndFlushCloneOptions(DirectoryInfo dir, VolumeCapabilities caps)
    {
        string src = Path.Combine(dir.FullName, "src.bin");
        string dst1 = Path.Combine(dir.FullName, "atomic.bin");
        string dst2 = Path.Combine(dir.FullName, "flushed.bin");
        byte[] data = new byte[checked((int)caps.ClusterBytes * 4 + 29)];
        new Random(302).NextBytes(data);
        File.WriteAllBytes(src, data);
        File.SetAttributes(src, FileAttributes.ReadOnly);
        try
        {
            var r1 = ReFS.CloneFile(src, dst1, new() { Mode = CloneMode.RequireBlockClone, AtomicSourceClone = true });
            var r2 = ReFS.CloneFile(src, dst2, new() { Mode = CloneMode.RequireBlockClone, AtomicSourceClone = true, FlushSourceBeforeClone = true });
            Check(r1.UsedBlockCloning && r1.ClonedBytes == 4L * caps.ClusterBytes && File.ReadAllBytes(dst1).SequenceEqual(data) &&
                  r2.UsedBlockCloning && r2.ClonedBytes == 4L * caps.ClusterBytes && File.ReadAllBytes(dst2).SequenceEqual(data),
                "AtomicSourceClone (_EX SOURCE_ATOMIC) and FlushSourceBeforeClone (read-only view flush) succeed on read-only ReFS source");
        }
        finally
        {
            File.SetAttributes(src, FileAttributes.Normal);
        }
    }

    private static void StrongUsnChecks(DirectoryInfo dir, bool requireActiveJournal)
    {
        string path = Path.Combine(dir.FullName, "usn.bin");
        File.WriteAllBytes(path, new byte[4096]);

        var readStamp = ReFS.TryReadFileVersion(path);
        var strongStamp = ReFS.TryEstablishFileVersion(path, flushPageCache: true);
        if (!requireActiveJournal && strongStamp is null)
        {
            Console.WriteLine("SKIP Strong USN check on portable volume (no active USN journal)");
            return;
        }
        Check(readStamp is not null && strongStamp is not null &&
              strongStamp.Value.VolumeSerial == readStamp.Value.VolumeSerial &&
              strongStamp.Value.FileId == readStamp.Value.FileId &&
              strongStamp.Value.Usn >= readStamp.Value.Usn,
            "TryEstablishFileVersion stamps an unprivileged Strong USN");
        Check(!ReFS.HasFileVersionChanged(path, strongStamp!.Value), "HasFileVersionChanged is false before any write");

        // Critical BuildXL guarantee: even on a single open write handle, writing after a Strong USN MUST advance USN.
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            fs.WriteByte(0xAB);
            fs.Flush();
            Check(ReFS.HasFileVersionChanged(path, strongStamp.Value),
                "first write after Strong USN advances USN immediately");
            var mid = ReFS.TryEstablishFileVersion(path, flushPageCache: false);
            Check(mid is null || mid.Value.Usn >= strongStamp.Value.Usn, "writer handle blocks exclusive Strong USN or advances");
        }

        var afterWrite = ReFS.TryEstablishFileVersion(path, flushPageCache: true);
        Check(afterWrite is not null && afterWrite.Value.Usn > strongStamp.Value.Usn &&
              !ReFS.HasFileVersionChanged(path, afterWrite.Value),
            "re-established Strong USN tracks subsequent stable state");

        // Read-only file still supports unprivileged Strong USN stamping.
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var roStamp = ReFS.TryEstablishFileVersion(path, flushPageCache: false);
            Check(roStamp is not null && !ReFS.HasFileVersionChanged(path, roStamp.Value),
                "Strong USN stamping works on ReadOnly files without elevation");
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    private static void SharedExtentsAndZeroReadSync(DirectoryInfo dir, VolumeCapabilities caps)
    {
        int cluster = checked((int)caps.ClusterBytes);
        string srcDir = dir.CreateSubdirectory("src").FullName;
        string dstDir = Path.Combine(dir.FullName, "dst");

        byte[] alignedData = new byte[Math.Max(cluster * 16, 256 * 1024)];
        byte[] tailedData = new byte[cluster * 4 + 13];
        new Random(303).NextBytes(alignedData);
        new Random(304).NextBytes(tailedData);
        string sAligned = Path.Combine(srcDir, "aligned.bin");
        string sTailed = Path.Combine(srcDir, "tailed.bin");
        using (var fs = new FileStream(sAligned, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(alignedData); fs.Flush(true); }
        using (var fs = new FileStream(sTailed, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(tailedData); fs.Flush(true); }

        var initial = ReFS.SyncDirectory(srcDir, dstDir, new() { Mode = CloneMode.RequireBlockClone });
        Check(initial.Files == 2 && initial.UsedBlockCloning, "initial ReFS SyncDirectory clones both files");

        string dAligned = Path.Combine(dstDir, "aligned.bin");
        string dTailed = Path.Combine(dstDir, "tailed.bin");
        var repAligned = ReFS.InspectSharedExtents(sAligned, dAligned);
        var repTailed = ReFS.InspectSharedExtents(sTailed, dTailed);
        Check(repAligned.SameVolume && repAligned.FullyShared && repAligned.SharedBytes == alignedData.Length && repAligned.DistinctBytes == 0,
            $"O(E1+E2) InspectSharedExtents detects 100% shared aligned file: {repAligned}");
        Check(repTailed.SameVolume && !repTailed.FullyShared && repTailed.SharedBytes == cluster * 4L && repTailed.DistinctBytes == 13,
            $"O(E1+E2) InspectSharedExtents honestly reports aligned prefix shared and 13B tail distinct: {repTailed}");

        // VerifyContents=true MUST catch even an UNFLUSHED 1-byte CoW write in page cache (ReFS delayed CoW still
        // reports the old LCN before flush, so VerifyContents must never skip distinct files on LCN alone!).
        DateTime alignedTime = File.GetLastWriteTimeUtc(dAligned);
        using (var w = File.OpenWrite(dAligned)) { w.WriteByte((byte)~alignedData[0]); } // intentionally unflushed!
        File.SetLastWriteTimeUtc(dAligned, alignedTime);
        var repairedUnflushed = ReFS.SyncDirectory(srcDir, dstDir, new() { Mode = CloneMode.RequireBlockClone, VerifyContents = true });
        Check(repairedUnflushed.Files == 1 && repairedUnflushed.UnchangedFiles == 1 && File.ReadAllBytes(dAligned).SequenceEqual(alignedData),
            "VerifyContents=true catches unflushed ReFS delayed-CoW 1-byte divergence despite identical cached LCN");

        // Soundness check on non-aligned tail corruption too.
        DateTime origTime = File.GetLastWriteTimeUtc(dTailed);
        using (var w = File.OpenWrite(dTailed)) { w.Position = tailedData.Length - 1; w.WriteByte((byte)~tailedData[^1]); }
        File.SetLastWriteTimeUtc(dTailed, origTime);
        var repairedTail = ReFS.SyncDirectory(srcDir, dstDir, new() { Mode = CloneMode.RequireBlockClone, VerifyContents = true });
        Check(repairedTail.Files == 1 && repairedTail.UnchangedFiles == 1 && File.ReadAllBytes(dTailed).SequenceEqual(tailedData),
            "VerifyContents=true catches and repairs 1-byte tail corruption");

        // Mutate 1 byte in cluster 0 and FLUSH so ReFS commits allocate-on-write -> SharedBytes shrinks by 1 cluster!
        using (var w = File.OpenWrite(dAligned)) { w.WriteByte((byte)~alignedData[0]); w.Flush(true); }
        var afterCow = ReFS.InspectSharedExtents(sAligned, dAligned);
        Check(afterCow.SameVolume && !afterCow.FullyShared && afterCow.SharedBytes == alignedData.Length - cluster && afterCow.DistinctBytes == cluster,
            $"flushed CoW write shrinks SharedBytes by one cluster: {afterCow}");
    }

    private static void SparsePhysicalCopy(DirectoryInfo dir, DirectoryInfo? crossDir = null)
    {
        string src = Path.Combine(dir.FullName, "sparse_32m.bin");
        const long logicalSize = 32L * 1024 * 1024;
        byte[] chunkA = new byte[64 * 1024], chunkB = new byte[64 * 1024];
        new Random(305).NextBytes(chunkA);
        new Random(306).NextBytes(chunkB);
        using (var h = CreateFileW(src, 0xC0000000u, 0, 0, 1, 0x80, 0))
        {
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            byte one = 1;
            if (!DeviceIoControlByte(h, 0x000900C4, ref one, 1, 0, 0, out _, 0))
            {
                Console.WriteLine("SKIP sparse physical copy check (volume does not support sparse files)");
                return;
            }
            long sz = logicalSize;
            SetFileInformationByHandleLong(h, 6, ref sz, sizeof(long));
            RandomAccess.Write(h, chunkA, 4L * 1024 * 1024);
            RandomAccess.Write(h, chunkB, 28L * 1024 * 1024);
            FlushFileBuffers(h);
        }
        static string Sha256File(string p) { using var s = File.OpenRead(p); return Convert.ToHexString(SHA256.HashData(s)); }
        string expectedSha = Sha256File(src);

        string dst = Path.Combine((crossDir ?? dir).FullName, "sparse_copy.bin");
        var report = ReFS.CloneFile(src, dst, new() { Mode = CloneMode.PhysicalCopy });
        byte[] verifyA = new byte[chunkA.Length], verifyB = new byte[chunkB.Length];
        using (var verifyFs = new FileStream(dst, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            verifyFs.Position = 4L * 1024 * 1024;
            verifyFs.ReadExactly(verifyA);
            verifyFs.Position = 28L * 1024 * 1024;
            verifyFs.ReadExactly(verifyB);
            verifyFs.Flush(true);
        }
        Check(!report.UsedBlockCloning && report.CopiedBytes == logicalSize &&
              new FileInfo(dst).Length == logicalSize &&
              File.GetAttributes(dst).HasFlag(FileAttributes.SparseFile) &&
              verifyA.SequenceEqual(chunkA) && verifyB.SequenceEqual(chunkB) &&
              Sha256File(dst) == expectedSha,
            "sparse physical copy preserves exact logical size, sparse attribute, payload blocks and SHA-256");

        uint lo = GetCompressedFileSizeW(dst, out uint hi);
        long onDisk = ((long)hi << 32) | lo;
        Check(onDisk >= 128L * 1024 && onDisk < 2L * 1024 * 1024,
            $"sparse physical copy preserved sparse holes on disk (logical={logicalSize}, allocated={onDisk})");
    }

    private static void DryRunDedupeChecks(DirectoryInfo dir)
    {
        byte[] a = new byte[64 * 1024], b = new byte[64 * 1024];
        new Random(307).NextBytes(a);
        Array.Copy(a, b, a.Length);
        b[a.Length / 2] ^= 0xFF; // Identical first/last 4 KiB sample, differs in middle!
        File.WriteAllBytes(Path.Combine(dir.FullName, "a1.bin"), a);
        File.WriteAllBytes(Path.Combine(dir.FullName, "a2.bin"), a);
        File.WriteAllBytes(Path.Combine(dir.FullName, "b1.bin"), b);
        File.WriteAllBytes(Path.Combine(dir.FullName, "tiny.bin"), [1, 2, 3]);

        var dry = ReFS.DeduplicateExtents(dir.FullName, new() { DryRun = true });
        Check(dry.FilesScanned == 4 && dry.CandidateGroups == 1 && dry.FilesDeduplicated == 1 && dry.ReclaimedBytes >= 64 * 1024,
            $"DeduplicateExtents DryRun isolates exact duplicate despite same-edge collision: {dry}");
    }

    private static void DeduplicateNativeChecks(DirectoryInfo dir, VolumeCapabilities caps)
    {
        int cluster = checked((int)caps.ClusterBytes);
        int sizeAligned = Math.Max(cluster * 16, 64 * 1024);
        int sizeTailed = sizeAligned + 19;
        byte[] data1 = new byte[sizeAligned], data2 = new byte[sizeTailed], diffMid = new byte[sizeAligned];
        new Random(308).NextBytes(data1);
        new Random(309).NextBytes(data2);
        Array.Copy(data1, diffMid, data1.Length);
        diffMid[data1.Length / 2] ^= 0x55; // Same head+tail sample, different middle.

        string f1 = Path.Combine(dir.FullName, "a1.bin");
        string f2 = Path.Combine(dir.FullName, "a2.bin");
        string f3 = Path.Combine(dir.FullName, "a3_ro.bin");
        string t1 = Path.Combine(dir.FullName, "t1.bin");
        string t2 = Path.Combine(dir.FullName, "t2.bin");
        string dm = Path.Combine(dir.FullName, "diff_mid.bin");

        foreach (var (p, d) in new[] { (f1, data1), (f2, data1), (f3, data1), (t1, data2), (t2, data2), (dm, diffMid) })
        {
            using var fs = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None);
            fs.Write(d);
            fs.Flush(true);
        }
        DateTime fixedTime = new(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(f3, fixedTime);
        File.SetAttributes(f3, FileAttributes.ReadOnly);

        Guid? f3IdBefore = OperatingSystem.IsWindows() ? GetFileId(f3) : null;

        try
        {
            var dry = ReFS.DeduplicateExtents(dir.FullName, new() { DryRun = true });
            Check(dry.CandidateGroups == 2 && dry.FilesDeduplicated == 3 && dry.ReclaimedBytes == sizeAligned * 3L,
                $"native DeduplicateExtents DryRun forecasts 3 files / {sizeAligned * 3L} B: {dry}");

            var run1 = ReFS.DeduplicateExtents(dir.FullName, new() { AtomicSourceClone = true });
            Check(run1.CandidateGroups == 2 && run1.FilesDeduplicated == 3 && run1.ReclaimedBytes == sizeAligned * 3L,
                $"native DeduplicateExtents deduplicates 3 files in place: {run1}");

            Check(File.GetAttributes(f3).HasFlag(FileAttributes.ReadOnly) &&
                  File.GetLastWriteTimeUtc(f3) == fixedTime &&
                  File.ReadAllBytes(f3).SequenceEqual(data1) &&
                  File.ReadAllBytes(t2).SequenceEqual(data2) &&
                  File.ReadAllBytes(dm).SequenceEqual(diffMid),
                "in-place dedup preserves ReadOnly, mtime, exact bytes and ignores same-edge non-duplicates");

            if (OperatingSystem.IsWindows())
            {
                Check(GetFileId(f3) == f3IdBefore, "in-place dedup preserves FileId without replacing the file");
                var extA = ReFS.InspectSharedExtents(f1, f3);
                var extT = ReFS.InspectSharedExtents(t1, t2);
                Check(extA.FullyShared && extT.SharedBytes == sizeAligned,
                    $"post-dedup extent inspection confirms physical sharing: aligned={extA.FullyShared}, tailed={extT.SharedBytes}");

                // Idempotency: second run skips all 3 already-shared files with 0 new deduplications!
                var run2 = ReFS.DeduplicateExtents(dir.FullName);
                Check(run2.FilesDeduplicated == 0 && run2.AlreadySharedFiles == 3,
                    $"second DeduplicateExtents run skips already-shared files cleanly: {run2}");
            }

            // CoW isolation: mutating f2 leaves f1 and f3 untouched!
            using (var w = File.OpenWrite(f2)) w.WriteByte((byte)~data1[0]);
            Check(File.ReadAllBytes(f1).SequenceEqual(data1) && File.ReadAllBytes(f3).SequenceEqual(data1),
                "deduplicated files remain strictly Copy-on-Write isolated");
        }
        finally
        {
            if (File.Exists(f3)) File.SetAttributes(f3, FileAttributes.Normal);
        }
    }

    private static Guid GetFileId(string path)
    {
        using var h = CreateFileW(path, 0x80u, 7, 0, 3, 0x02000000, 0);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!GetFileInformationByHandleEx(h, 18, out var info, Marshal.SizeOf<FileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return info.Id;
    }

    private static void Check(bool result, string label)
    {
        if (!result) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    [StructLayout(LayoutKind.Sequential)] private struct IntegritySet { public ushort ChecksumAlgorithm, Reserved; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct FileIdInfo { public ulong VolumeSerial; public Guid Id; }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disp, uint flags, nint tmpl);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControlIntegrity(SafeFileHandle h, uint code, ref IntegritySet inp, int inSize, nint outp, int outSize, out uint ret, nint ov);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControlByte(SafeFileHandle h, uint code, ref byte inp, int inSize, nint outp, int outSize, out uint ret, nint ov);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandleLong(SafeFileHandle h, int cls, ref long info, int size);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, out FileIdInfo info, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle h);
}
