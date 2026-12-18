using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Security.Cryptography;

namespace FuFuReFS;

public sealed record DeduplicateOptions
{
    /// <summary>Minimum file length to consider. Effective threshold is always at least the volume cluster size.</summary>
    public long MinFileBytes { get; init; }
    public int MaxParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 8);
    /// <summary>Identify duplicate groups and estimate reclaimable bytes without modifying any files.</summary>
    public bool DryRun { get; init; }
    /// <summary>Use <c>FSCTL_DUPLICATE_EXTENTS_TO_FILE_EX</c> with <c>SOURCE_ATOMIC</c> on Windows.</summary>
    public bool AtomicSourceClone { get; init; }
    /// <summary>Flush cached source pages via read-only view before Windows extent deduplication.</summary>
    public bool FlushSourceBeforeClone { get; init; }
    /// <summary>Patterns relative to the root directory. An empty list selects everything.</summary>
    public IReadOnlyList<string> Include { get; init; } = [];
    /// <summary>Excluded subtrees are never opened. Exclusion takes precedence over inclusion.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
    internal bool Filtered => Include.Count != 0 || Exclude.Count != 0;
}

public readonly record struct DeduplicateReport(long FilesScanned, long CandidateGroups, long FilesDeduplicated,
    long AlreadySharedFiles, long ReclaimedBytes, long ReferenceLimitRotations, long SkippedFiles);

public static partial class ReFS
{
    private const int DedupeSampleBytes = 4096;
    private const long LinuxDedupeChunkBytes = 16L * 1024 * 1024;

    /// <summary>
    /// Deduplicates identical regular files under <paramref name="rootDirectory"/> in place using native Copy-on-Write
    /// extent sharing (<c>FSCTL_DUPLICATE_EXTENTS_TO_FILE(_EX)</c> on Windows ReFS/WinBtrfs/SMB3, <c>FIDEDUPERANGE</c>
    /// on Linux Btrfs/XFS). Never creates hard links and never follows symbolic links or junctions.
    /// </summary>
    public static DeduplicateReport DeduplicateExtents(string rootDirectory, DeduplicateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        if (options.MinFileBytes < 0 || options.MaxParallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Include);
        ArgumentNullException.ThrowIfNull(options.Exclude);

        string root = Full(rootDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        NoLinks(root);

        var caps = Probe(root);
        if (!options.DryRun)
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("In-place extent deduplication requires Windows or Linux.");
            if (!caps.SupportsBlockCloning || caps.ClusterBytes == 0)
                throw new NotSupportedException(caps.UnavailableReason ?? "The volume does not support CoW extent deduplication.");
        }

        uint cluster = caps.ClusterBytes > 0 ? caps.ClusterBytes : 4096u;
        long minBytes = Math.Max((long)cluster, options.MinFileBytes);
        var selection = options.Filtered ? new PathSelection(options.Include, options.Exclude) : null;

        // Stage 1: zero-I/O size grouping.
        var bySize = new Dictionary<long, List<string>>();
        long scanned = 0;
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(root);
        while (pendingDirs.TryPop(out var dir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relDir = selection == null ? "" : Path.GetRelativePath(root, dir);
            if (relDir == ".") relDir = "";
            var entries = new FileSystemEnumerable<(string Name, bool IsDir, bool IsLink, long Length)>(
                dir,
                static (ref FileSystemEntry e) =>
                    (e.FileName.ToString(), e.IsDirectory, e.Attributes.HasFlag(FileAttributes.ReparsePoint), e.IsDirectory ? 0L : e.Length),
                AllEntries);
            foreach (var item in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.IsLink) continue;
                string full = Path.Combine(dir, item.Name);
                string rel = selection == null ? "" : (relDir.Length == 0 ? item.Name : Path.Combine(relDir, item.Name));
                if (selection != null && !selection.Allows(rel, item.IsDir)) continue;
                if (item.IsDir) { pendingDirs.Push(full); continue; }
                scanned++;
                if (item.Length < minBytes) continue;
                if (!bySize.TryGetValue(item.Length, out var list)) bySize[item.Length] = list = [];
                list.Add(full);
            }
        }

        // Stage 2: fast head+tail 4 KiB sampling in parallel to prune size collisions cheaply.
        var sampleBuckets = new ConcurrentDictionary<(long Size, string SampleHash), ConcurrentBag<string>>();
        var sizeCandidates = bySize.Where(kv => kv.Value.Count > 1).SelectMany(kv => kv.Value.Select(p => (kv.Key, Path: p))).ToArray();
        long skipped = 0;
        if (sizeCandidates.Length > 0)
        {
            Parallel.ForEach(sizeCandidates,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxParallelism, CancellationToken = cancellationToken },
                entry =>
                {
                    try
                    {
                        string sample = HashEdgeSample(entry.Path, entry.Key, cancellationToken);
                        sampleBuckets.GetOrAdd((entry.Key, sample), static _ => []).Add(entry.Path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        Interlocked.Increment(ref skipped);
                    }
                });
        }

        // Stage 3: full SHA-256 verification and in-place CoW extent sharing.
        var hashGroups = new Dictionary<(long Size, string Sha256), List<string>>();
        foreach (var kv in sampleBuckets)
        {
            if (kv.Value.Count < 2) continue;
            var paths = kv.Value.ToArray();
            Array.Sort(paths, PathComparer);
            var hashes = new (string Path, string? Sha)[paths.Length];
            Parallel.For(0, paths.Length,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxParallelism, CancellationToken = cancellationToken },
                i =>
                {
                    try { hashes[i] = (paths[i], HashFile(paths[i], cancellationToken)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        Interlocked.Increment(ref skipped);
                        hashes[i] = (paths[i], null);
                    }
                });
            foreach (var (p, sha) in hashes)
            {
                if (sha == null) continue;
                var key = (kv.Key.Size, sha);
                if (!hashGroups.TryGetValue(key, out var group)) hashGroups[key] = group = [];
                group.Add(p);
            }
        }

        long candidateGroups = 0, deduplicated = 0, alreadyShared = 0, reclaimed = 0, rotations = 0;
        foreach (var ((size, expectedSha), files) in hashGroups)
        {
            if (files.Count < 2) continue;
            candidateGroups++;
            long alignedBytes = size - size % cluster;
            string canonical = files[0];
            for (int i = 1; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string candidate = files[i];
                if (OperatingSystem.IsWindows())
                {
                    var ext = InspectSharedExtents(canonical, candidate);
                    if (ext.SameVolume && ext.SharedBytes >= alignedBytes && alignedBytes > 0)
                    {
                        alreadyShared++;
                        continue;
                    }
                }
                if (options.DryRun)
                {
                    deduplicated++;
                    reclaimed += alignedBytes;
                    continue;
                }

                var outcome = OperatingSystem.IsWindows()
                    ? DedupePairWindows(canonical, candidate, size, alignedBytes, expectedSha, options, cancellationToken)
                    : DedupePairLinux(canonical, candidate, size, alignedBytes, expectedSha, cancellationToken);

                switch (outcome)
                {
                    case DedupeOutcome.Deduplicated:
                        deduplicated++;
                        reclaimed += alignedBytes;
                        break;
                    case DedupeOutcome.AlreadyShared:
                        alreadyShared++;
                        break;
                    case DedupeOutcome.RefLimitHit:
                        // Promote this duplicate as the new canonical source for remaining group members (RotatingCloneSource strategy).
                        canonical = candidate;
                        rotations++;
                        break;
                    default:
                        skipped++;
                        break;
                }
            }
        }

        return new(scanned, candidateGroups, deduplicated, alreadyShared, reclaimed, rotations, skipped);
    }

    private enum DedupeOutcome { Deduplicated, AlreadyShared, RefLimitHit, Skipped }

    private static string HashEdgeSample(string path, long size, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        if (fs.Length != size) throw new IOException("Length changed during sampling: " + path);
        int headLen = (int)Math.Min(DedupeSampleBytes, size);
        int tailLen = size > DedupeSampleBytes ? (int)Math.Min(DedupeSampleBytes, size - headLen) : 0;
        var buf = ArrayPool<byte>.Shared.Rent(headLen + tailLen);
        try
        {
            fs.ReadExactly(buf.AsSpan(0, headLen));
            if (tailLen > 0)
            {
                fs.Position = size - tailLen;
                fs.ReadExactly(buf.AsSpan(headLen, tailLen));
            }
            return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, headLen + tailLen)));
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    private static DedupeOutcome DedupePairWindows(string canonical, string candidate, long size, long alignedBytes,
        string expectedSha, DeduplicateOptions options, CancellationToken ct)
    {
        if (alignedBytes <= 0) return DedupeOutcome.Skipped;
        string longCan = Native.LongPath(canonical);
        string longDup = Native.LongPath(candidate);
        FileAttributes originalAttrs = default;
        bool clearedReadOnly = false;
        try
        {
            originalAttrs = File.GetAttributes(candidate);
            if (originalAttrs.HasFlag(FileAttributes.ReparsePoint)) return DedupeOutcome.Skipped;
            if (originalAttrs.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(candidate, originalAttrs & ~FileAttributes.ReadOnly);
                clearedReadOnly = true;
            }
            using var src = Native.OpenRead(longCan);
            using var dst = Native.OpenExistingReadWriteExclusive(longDup);
            var srcId = Native.TryFileIdentity(src, out ulong srcVol);
            var dstId = Native.TryFileIdentity(dst, out ulong dstVol);
            if (srcVol == 0 || srcVol != dstVol) return DedupeOutcome.Skipped;
            if (srcId is Guid sid && dstId is Guid did && sid == did) return DedupeOutcome.AlreadyShared;
            if (Native.GetFileSize(src) != size || Native.GetFileSize(dst) != size) return DedupeOutcome.Skipped;

            // Re-verify full SHA-256 directly on both open handles (canonical denies writers; candidate is exclusive)
            // so in-place extent remapping can never alter a single byte even if interrupted mid-call.
            long mtime = File.GetLastWriteTimeUtc(dst).ToFileTimeUtc();
            string sSha = HashOpenHandle(src, size, ct);
            string dSha = HashOpenHandle(dst, size, ct);
            if (sSha != expectedSha || dSha != expectedSha)
                return DedupeOutcome.Skipped;

            try
            {
                Native.CloneRanges(src, dst, alignedBytes, ct,
                    atomicSource: options.AtomicSourceClone, flushSource: options.FlushSourceBeforeClone);
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 347)
            {
                Native.SetLastWriteTime(dst, mtime, clearedReadOnly ? originalAttrs : null);
                clearedReadOnly = false;
                return DedupeOutcome.RefLimitHit;
            }
            catch (Win32Exception e) when (e.NativeErrorCode is 1 or 17 or 50 or 87)
            {
                Native.SetLastWriteTime(dst, mtime, clearedReadOnly ? originalAttrs : null);
                clearedReadOnly = false;
                return DedupeOutcome.Skipped;
            }

            Native.SetLastWriteTime(dst, mtime, clearedReadOnly ? originalAttrs : null);
            clearedReadOnly = false;
            return DedupeOutcome.Deduplicated;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return DedupeOutcome.Skipped;
        }
        finally
        {
            if (clearedReadOnly)
            {
                try { File.SetAttributes(candidate, originalAttrs); } catch { }
            }
        }
    }

    private static string HashOpenHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long expectedLength, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int bufSize = (int)Math.Min(1024 * 1024, Math.Max(64 * 1024, expectedLength));
        byte[] rented = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            long offset = 0;
            while (offset < expectedLength)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(bufSize, expectedLength - offset);
                int read = RandomAccess.Read(handle, rented.AsSpan(0, want), offset);
                if (read == 0) return "";
                hash.AppendData(rented, 0, read);
                offset += read;
            }
            // Reject concurrent growth beyond expectedLength.
            if (RandomAccess.Read(handle, rented.AsSpan(0, 1), offset) != 0) return "";
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private static DedupeOutcome DedupePairLinux(string canonical, string candidate, long size, long alignedBytes,
        string expectedSha, CancellationToken ct)
    {
        if (alignedBytes <= 0) return DedupeOutcome.Skipped;
        try
        {
            var attrs = File.GetAttributes(candidate);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) return DedupeOutcome.Skipped;
            var mtime = File.GetLastWriteTimeUtc(candidate);
            using var src = File.OpenHandle(canonical, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var dst = File.OpenHandle(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (RandomAccess.GetLength(src) != size || RandomAccess.GetLength(dst) != size)
                return DedupeOutcome.Skipped;

            // Linux FIDEDUPERANGE locks both inodes and compares every byte inside the kernel before merging extents.
            long totalDeduped = 0;
            for (long offset = 0; offset < alignedBytes;)
            {
                ct.ThrowIfCancellationRequested();
                long chunk = Math.Min(LinuxDedupeChunkBytes, alignedBytes - offset);
                if (!Native.TryDedupeRangeLinux(src, dst, offset, chunk, out long done, out int status, out _))
                    return DedupeOutcome.Skipped;
                if (status != 0 || done <= 0)
                    return DedupeOutcome.Skipped; // 1 = DIFFERS or negative errno.
                totalDeduped += done;
                offset += done;
            }
            File.SetLastWriteTimeUtc(dst, mtime);
            return totalDeduped > 0 ? DedupeOutcome.Deduplicated : DedupeOutcome.Skipped;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return DedupeOutcome.Skipped;
        }
    }
}
