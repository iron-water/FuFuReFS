using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

public static partial class ReFS
{
    private const int InitialWorkerBufferBytes = 64 * 1024;
    private const int LargeCopyPreallocThreshold = 64 * 1024;
    private const int FlatDirectoryChunkSize = 16;

    private readonly record struct FileMeta(string SourcePath, string DestPath, long Length, long FileTimeUtc, DateTime LastWriteUtc, bool IsSparse);
    private readonly record struct LinkMeta(string SourcePath, string DestPath, bool IsDirectory);
    private readonly record struct DirWork(string SourceDir, string DestDir, string? LongSourceDir, string? LongDestDir, bool SnapshotOnly = false);
    // Normalized source entry: IsDirectory is the raw attribute so links still know whether they name a directory.
    private readonly record struct SourceItem(bool IsDirectory, bool IsLink, bool IsSparse, string Name, long Length,
        long FileTimeUtc, DateTime LastWriteUtc, Guid? FileId);
    // Known/enumerated destination metadata for SyncCompareMode.FileId. FileId is null when unavailable.
    private readonly record struct DestMeta(bool IsDir, bool IsLink, long Length, long FileTimeUtc, DateTime LastWriteUtc, Guid? FileId);

    public static VolumeCapabilities Probe(string path) => Native.Probe(Full(path));

    public static CloneReport CloneFile(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var meter = options?.CollectTimings == true ? new Meter() : null;
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (o.Links is not null || o.Filtered) throw new ArgumentException("Link mappings and filters apply to directory clones only.", nameof(options));
        if (o.Policy is not null || o.ManifestSink is not null)
            throw new ArgumentException("Entry policies and manifest sinks apply to directory clones only.", nameof(options));
        var attrs = File.GetAttributes(src);
        if (attrs.HasFlag(FileAttributes.Directory)) throw new IOException("Expected a source file: " + src);
        uint cluster = Cluster(src, dest, o.Mode);
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(src);
            byte[]? buffer = null;
            try
            {
                var report = CopyFileWindows(Native.LongPath(src), Native.LongPath(dest), info.Length, info.LastWriteTimeUtc.ToFileTimeUtc(),
                    attrs.HasFlag(FileAttributes.SparseFile), cluster, o, ref buffer, verifyExactSize: true, meter, cancellationToken);
                return report with { Timings = meter?.Finish() };
            }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        var portable = CopyFilePortable(src, dest, new FileInfo(src).LastWriteTimeUtc, o, null, meter, cancellationToken, cluster);
        return portable with { Timings = meter?.Finish() };
    }

    public static CloneReport CloneDirectory(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var meter = options?.CollectTimings == true ? new Meter() : null;
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        ValidateNonOverlapping(src, dest);
        var map = ResolveLinkMapping(src, dest, o);
        uint cluster = Cluster(src, dest, o.Mode);
        using (meter?.Time(Phase.Creation)) Native.NewDirectory(dest); // Only clean up our own output.
        try
        {
            var result = CloneDirectoryCore(src, dest, map, cluster, o, meter, cancellationToken);
            return result with { Timings = meter?.Finish() };
        }
        catch
        {
            try { DeleteTreeCore(dest, o.MaxParallelism, CancellationToken.None); }
            catch { /* Best-effort cleanup of our partial output; preserve the original failure. */ }
            throw;
        }
    }

    /// <summary>
    /// Incrementally mirrors <paramref name="source"/> into <paramref name="destination"/>.
    /// Unchanged regular files (matching size and last-write timestamp) and unchanged links are skipped;
    /// changed or new files are block-cloned on ReFS (or physically copied), and stale entries are removed.
    /// <see cref="CloneOptions.SyncCompare"/> can require a byte comparison, or an identity check against
    /// <see cref="CloneOptions.KnownDestination"/> so a destination is never skipped on metadata alone.
    /// </summary>
    public static SyncReport SyncDirectory(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var meter = options?.CollectTimings == true ? new Meter() : null;
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        ValidateNonOverlapping(src, dest);
        var map = ResolveLinkMapping(src, dest, o);

        if (o.Filtered) throw new ArgumentException("SyncDirectory mirrors the entire tree. Filters apply only to directory clones.", nameof(options));
        if (o.Policy is not null || o.ManifestSink is not null)
            throw new ArgumentException("Entry policies and manifest sinks apply only to directory clones.", nameof(options));
        if (o.SyncCompare == SyncCompareMode.FileId && o.KnownDestination is null)
            throw new ArgumentException("SyncCompareMode.FileId requires a KnownDestination manifest.", nameof(options));
        if (o.Tracker != null)
        {
            if (o.KnownDestination is not null || o.SyncCompare == SyncCompareMode.FileId)
                throw new ArgumentException("KnownDestination and FileId comparison cannot be combined with a SyncTracker.", nameof(options));
            return SyncTracked(src, dest, map, o, meter, cancellationToken);
        }
        if (!Directory.Exists(dest))
        {
            if (File.Exists(dest)) throw new IOException("Destination exists as a file: " + dest);
            var cloned = CloneDirectory(src, dest, o, cancellationToken);
            return new(cloned.Files, cloned.Directories, cloned.Links, cloned.ClonedBytes, cloned.CopiedBytes,
                cloned.ReferenceLimitFallbacks, 0, 0, 0, 0) { Timings = cloned.Timings, DirectoriesScanned = cloned.Directories };
        }

        NoLinks(dest);
        uint cluster = Cluster(src, dest, o.Mode);
        var result = SyncDirectoryCore(src, dest, map, cluster, o, meter, cancellationToken);
        return result with { Timings = meter?.Finish() };
    }

    private static CloneReport CloneDirectoryCore(string src, string dest, LinkMapping map, uint cluster, CloneOptions o, Meter? meter, CancellationToken ct)
    {
        bool win = OperatingSystem.IsWindows();
        var dirQueue = new ConcurrentQueue<DirWork>();
        var selection = o.Filtered ? new PathSelection(o.Include, o.Exclude) : null;
        var chunkQueue = new ConcurrentQueue<FileMeta[]>();
        dirQueue.Enqueue(new(src, dest, win ? Native.LongPath(src) : null, win ? Native.LongPath(dest) : null));

        int pending = 1;
        long totalDirectories = 1;
        var totals = new Totals();
        using var ready = new SemaphoreSlim(pending);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new ConcurrentQueue<Exception>();

        int workers = o.MaxParallelism;
        RunWorkers(workers, RunWorker);

        ThrowIfFailed(errors, ct);
        return totals.Report(Interlocked.Read(ref totalDirectories));

        void RunWorker()
        {
            var local = new Totals { Clock = meter == null ? null : new Meter() };
            byte[]? buffer = null;
            try
            {
                while (true)
                {
                    ready.Wait(cts.Token);
                    if (dirQueue.TryDequeue(out var dir)) ProcessDirectory(dir, local, ref buffer);
                    else if (chunkQueue.TryDequeue(out var files))
                    {
                        foreach (var file in files) CopyEntry(file, cluster, o, ref buffer, local, cts.Token);
                    }
                    else break; // Last item woke all waiting workers.
                    if (Interlocked.Decrement(ref pending) == 0) ready.Release(workers);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { errors.Enqueue(ex); cts.Cancel(); }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                lock (totals)
                {
                    totals.Add(local.Report(0));
                    meter?.Add(local.Clock!);
                }
            }
        }

        void ProcessDirectory(DirWork dir, Totals local, ref byte[]? buffer)
        {
            string fromRoot = selection == null && o.Policy == null && o.ManifestSink == null ? "" : Path.GetRelativePath(src, dir.SourceDir);
            string relative = fromRoot == "." ? "" : fromRoot;
            var policy = o.Policy;
            var sink = o.ManifestSink;
            FileMeta[]? batch = null;
            int buffered = 0;
            List<LinkMeta>? links = null;

            if (sink is null)
            {
                var entries = new FileSystemEnumerable<SourceItem>(
                    dir.SourceDir,
                    static (ref FileSystemEntry e) =>
                    {
                        var attrs = e.Attributes;
                        bool isDir = e.IsDirectory, isLink = attrs.HasFlag(FileAttributes.ReparsePoint);
                        var lw = e.LastWriteTimeUtc;
                        return new(isDir, isLink, attrs.HasFlag(FileAttributes.SparseFile), e.FileName.ToString(),
                            isDir || isLink ? 0L : e.Length, isDir || isLink ? 0L : lw.ToFileTime(), lw.UtcDateTime, null);
                    },
                    AllEntries);
                foreach (var entry in local.Clock?.Enumerate(entries) ?? entries) Handle(entry, ref buffer);
            }
            else
            {
                // The identity-aware pass returns file IDs with the directory metadata, as CaptureManifest records them.
                var visited = new List<DirectoryIdentities.Entry>(FlatDirectoryChunkSize);
                using (local.Clock?.Time(Phase.Enumeration)) DirectoryIdentities.Visit(dir.SourceDir, visited.Add, cts.Token);
                foreach (var item in local.Clock?.Enumerate(visited) ?? visited)
                {
                    var attrs = item.Attributes;
                    Handle(new(attrs.HasFlag(FileAttributes.Directory), item.Link, attrs.HasFlag(FileAttributes.SparseFile), item.Name,
                        item.Length, UtcToFileTime(item.UtcTicks), new DateTime(item.UtcTicks, DateTimeKind.Utc), item.Id), ref buffer);
                }
            }

            for (int i = 0; i < buffered; i++) CopyEntry(batch![i], cluster, o, ref buffer, local, cts.Token);

            if (links is not null)
            {
                foreach (var link in links)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    using var rewrite = local.Clock?.Time(Phase.Links);
                    CopyLink(link.SourcePath, link.IsDirectory, link.DestPath, map);
                    local.Links++;
                }
            }

            void Handle(in SourceItem e, ref byte[]? localBuffer)
            {
                cts.Token.ThrowIfCancellationRequested();
                string child = relative.Length == 0 ? e.Name : Path.Combine(relative, e.Name);
                bool directory = e.IsDirectory && !e.IsLink;
                if (selection != null && !selection.Allows(child, directory)) return;
                var decision = PolicyFor(child);
                if (decision == EntryPolicy.Exclude) return;
                // SnapshotOnly is materialized exactly like Track; only the manifest mark and the ordinary diff change.
                bool snapshotOnly = dir.SnapshotOnly || decision == EntryPolicy.SnapshotOnly;
                if (snapshotOnly) local.SnapshotOnly++;

                if (sink is not null)
                {
                    if (e.IsLink) sink.Add(CaptureLink(src, child, e.IsDirectory, e.FileId) with { SnapshotOnly = snapshotOnly });
                    else if (directory) sink.Add(new TreeEntry(child, EntryKind.Directory, FileId: e.FileId) { SnapshotOnly = snapshotOnly });
                    else sink.Add(new TreeEntry(child, EntryKind.File, e.Length, e.LastWriteUtc.Ticks, e.FileId,
                        Mode: OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(Path.Combine(src, child))) { SnapshotOnly = snapshotOnly });
                }

                if (e.IsLink)
                {
                    links ??= [];
                    links.Add(new(Path.Combine(dir.SourceDir, e.Name), Path.Combine(dir.DestDir, e.Name), e.IsDirectory));
                    return;
                }
                if (directory)
                {
                    string source = Path.Combine(dir.SourceDir, e.Name), target = Path.Combine(dir.DestDir, e.Name);
                    string? longSource = win ? dir.LongSourceDir + "\\" + e.Name : null;
                    string? longTarget = win ? dir.LongDestDir + "\\" + e.Name : null;
                    using var create = local.Clock?.Time(Phase.Creation);
                    if (win) Native.NewDirectoryLong(longTarget!);
                    else Native.NewDirectory(target);
                    Interlocked.Increment(ref totalDirectories);
                    Interlocked.Increment(ref pending);
                    dirQueue.Enqueue(new(source, target, longSource, longTarget, snapshotOnly));
                    ready.Release();
                    return;
                }

                var meta = new FileMeta(win ? dir.LongSourceDir + "\\" + e.Name : Path.Combine(dir.SourceDir, e.Name),
                    win ? dir.LongDestDir + "\\" + e.Name : Path.Combine(dir.DestDir, e.Name),
                    e.Length, e.FileTimeUtc, e.LastWriteUtc, e.IsSparse);
                // Publish small batches during enumeration. Keep copying locally once enough work is queued.
                if (workers == 1 || batch == null && (!dirQueue.IsEmpty || Volatile.Read(ref pending) >= workers * 2))
                {
                    CopyEntry(meta, cluster, o, ref localBuffer, local, cts.Token);
                    return;
                }
                batch ??= new FileMeta[FlatDirectoryChunkSize];
                batch[buffered++] = meta;
                if (buffered != batch.Length) return;
                Interlocked.Increment(ref pending);
                chunkQueue.Enqueue(batch);
                ready.Release();
                batch = null;
                buffered = 0;
            }

            EntryPolicy PolicyFor(string path)
            {
                if (policy is null) return EntryPolicy.Track;
                var decision = policy(path);
                if (!Enum.IsDefined(decision)) throw new ArgumentException("CloneOptions.Policy returned an undefined EntryPolicy value.", nameof(o));
                return decision;
            }
        }
    }

    private static long UtcToFileTime(long ticks) => new DateTime(ticks, DateTimeKind.Utc).ToFileTimeUtc();

    private static void RunWorkers(int count, Action worker)
    {
        if (count == 1) { worker(); return; }
        var tasks = new Task[count - 1];
        for (int i = 0; i < tasks.Length; i++) tasks[i] = Task.Run(worker);
        worker();
        Task.WaitAll(tasks);
    }

    private static SyncReport SyncDirectoryCore(string src, string dest, LinkMapping map, uint cluster, CloneOptions o, Meter? meter,
        CancellationToken ct, SyncTracker.Changes? dirty = null)
    {
        bool win = OperatingSystem.IsWindows();
        var comparer = PathComparer;
        bool fileIdMode = o.CompareFileId;
        var knownDestination = o.KnownDestination;
        var dirQueue = new ConcurrentQueue<(DirWork Dir, HashSet<string>? Names, string[]? Batch, bool Enumerate)>();
        if (dirty == null) dirQueue.Enqueue((new(src, dest, win ? Native.LongPath(src) : null, win ? Native.LongPath(dest) : null), null, null, true));
        else foreach (var (relative, names) in dirty)
        {
            string from = Path.Combine(src, relative), to = Path.Combine(dest, relative);
            var work = new DirWork(from, to, Native.LongPath(from), Native.LongPath(to));
            // A wide folder can contain the entire change set. Divide only known, disjoint file names.
            bool enumerate = dirty.NamespaceParents.Contains(relative);
            if (!enumerate && dirty.Count < o.MaxParallelism && names is { Count: >= 16 })
                foreach (var batch in names.Chunk(FlatDirectoryChunkSize)) dirQueue.Enqueue((work, null, batch, false));
            else dirQueue.Enqueue((work, names, null, enumerate));
        }
        int pending = dirQueue.Count;
        long totalDirectories = dirty == null ? 1 : 0, scanned = 0;
        long unchangedFiles = 0, unchangedLinks = 0, deletedFiles = 0, deletedDirs = 0;
        var totals = new Totals();
        using var ready = new SemaphoreSlim(pending);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new ConcurrentQueue<Exception>();

        int workers = dirty == null ? o.MaxParallelism : Math.Min(pending, o.MaxParallelism);
        RunWorkers(workers, RunWorker);

        ThrowIfFailed(errors, ct);
        var rep = totals.Report(Interlocked.Read(ref totalDirectories));
        return new(rep.Files, rep.Directories, rep.Links, rep.ClonedBytes, rep.CopiedBytes, rep.ReferenceLimitFallbacks,
            Interlocked.Read(ref unchangedFiles), Interlocked.Read(ref unchangedLinks),
            Interlocked.Read(ref deletedFiles), Interlocked.Read(ref deletedDirs)) { DirectoriesScanned = dirty?.Count ?? scanned };

        void RunWorker()
        {
            var local = new Totals { Clock = meter == null ? null : new Meter() };
            byte[]? buffer = null;
            try
            {
                while (true)
                {
                    ready.Wait(cts.Token);
                    if (!dirQueue.TryDequeue(out var work)) break;
                    Interlocked.Increment(ref scanned);
                    if (work.Batch != null) ProcessKnownFiles(work.Dir, work.Batch, local, ref buffer);
                    else if (!work.Enumerate && work.Names is { Count: <= 8 } names) ProcessKnownFiles(work.Dir, names, local, ref buffer);
                    else ProcessSyncDir(work.Dir, work.Names, local, ref buffer);
                    if (Interlocked.Decrement(ref pending) == 0) ready.Release(workers);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { errors.Enqueue(ex); cts.Cancel(); }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                lock (totals)
                {
                    totals.Add(local.Report(0));
                    unchangedFiles += local.Unchanged;
                    meter?.Add(local.Clock!);
                }
            }
        }

        void ProcessKnownFiles(DirWork dir, IEnumerable<string> names, Totals local, ref byte[]? buffer)
        {
            // A previously verified pair, with no namespace changes. Avoid walking a wide parent for one write.
            foreach (var name in names)
            {
                cts.Token.ThrowIfCancellationRequested();
                var a = new FileInfo(Path.Combine(dir.SourceDir, name));
                var b = new FileInfo(Path.Combine(dir.DestDir, name));
                if (!a.Exists || !b.Exists || ((a.Attributes | b.Attributes) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Tracked file changed type during sync: " + name);
                if (a.Length == b.Length && (!o.PreserveTimestamps || a.LastWriteTimeUtc == b.LastWriteTimeUtc) &&
                    SameContents(a.FullName, b.FullName, a.Length, local.Clock, cts.Token))
                {
                    local.Unchanged++;
                    continue;
                }
                RemoveExisting(local.Clock, b.FullName, false, false, false);
                var meta = new FileMeta(Native.LongPath(a.FullName), Native.LongPath(b.FullName), a.Length,
                    a.LastWriteTimeUtc.ToFileTimeUtc(), a.LastWriteTimeUtc, a.Attributes.HasFlag(FileAttributes.SparseFile));
                CopyEntry(meta, cluster, o, ref buffer, local, cts.Token);
            }
        }

        void ProcessSyncDir(DirWork dir, HashSet<string>? names, Totals local, ref byte[]? buffer)
        {
            var destEntries = new Dictionary<string, DestMeta>(comparer);
            if (fileIdMode && win)
            {
                // One metadata pass yields the live identities that SyncCompareMode.FileId checks against the manifest.
                var visited = new List<DirectoryIdentities.Entry>(FlatDirectoryChunkSize);
                using (local.Clock?.Time(Phase.Enumeration)) DirectoryIdentities.Visit(dir.DestDir, visited.Add, cts.Token);
                foreach (var d in local.Clock?.Enumerate(visited) ?? visited)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (names != null && !names.Contains(d.Name)) continue;
                    var stamp = new DateTime(d.UtcTicks, DateTimeKind.Utc);
                    destEntries[d.Name] = new(d.Attributes.HasFlag(FileAttributes.Directory), d.Link, d.Length, stamp.ToFileTimeUtc(), stamp, d.Id);
                }
            }
            else
            {
                var existing = new FileSystemEnumerable<(string Name, DestMeta Meta)>(
                    dir.DestDir,
                    static (ref FileSystemEntry e) =>
                    {
                        bool isDir = e.IsDirectory;
                        bool isLink = e.Attributes.HasFlag(FileAttributes.ReparsePoint);
                        var lw = e.LastWriteTimeUtc;
                        return (e.FileName.ToString(), new DestMeta(isDir, isLink, isDir || isLink ? 0L : e.Length,
                            isDir || isLink ? 0L : lw.ToFileTime(), lw.UtcDateTime, null));
                    },
                    AllEntries);
                foreach (var d in local.Clock?.Enumerate(existing) ?? existing)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (names != null && !names.Contains(d.Name)) continue;
                    destEntries[d.Name] = d.Meta;
                }
            }

            IReadOnlyDictionary<string, TreeEntry>? known = null;
            string relativeDir = "";
            if (fileIdMode)
            {
                string relative = Path.GetRelativePath(src, dir.SourceDir);
                relativeDir = relative == "." ? "" : relative;
                known = knownDestination!.ChildrenOf(relativeDir);
            }

            var srcEntries = new FileSystemEnumerable<(string Name, bool IsDir, bool IsLink, bool IsSparse, long Length, long FileTimeUtc, DateTime LastWriteUtc)>(
                dir.SourceDir,
                static (ref FileSystemEntry e) =>
                {
                    var attrs = e.Attributes;
                    bool isDir = e.IsDirectory;
                    bool isLink = attrs.HasFlag(FileAttributes.ReparsePoint);
                    var lw = e.LastWriteTimeUtc;
                    return (e.FileName.ToString(), isDir, isLink, attrs.HasFlag(FileAttributes.SparseFile),
                        isDir || isLink ? 0L : e.Length, isDir || isLink ? 0L : lw.ToFileTime(), lw.UtcDateTime);
                },
                AllEntries);

            foreach (var s in local.Clock?.Enumerate(srcEntries) ?? srcEntries)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (names != null && !names.Contains(s.Name)) continue;
                bool hadDest = destEntries.Remove(s.Name, out var dst);
                bool sameId = !fileIdMode || (dst.FileId != null && known != null &&
                    known.TryGetValue(Path.Combine(relativeDir, s.Name), out var recorded) && recorded.Kind == EntryKind.File &&
                    recorded.FileId == dst.FileId && recorded.Length == dst.Length && recorded.LastWriteUtcTicks == dst.LastWriteUtc.Ticks);
                if (hadDest && !s.IsDir && !s.IsLink && !dst.IsDir && !dst.IsLink && !o.CompareContents && sameId &&
                    dst.Length == s.Length && (win ? dst.FileTimeUtc == s.FileTimeUtc : dst.LastWriteUtc == s.LastWriteUtc))
                {
                    local.Unchanged++;
                    continue;
                }
                string sp = Path.Combine(dir.SourceDir, s.Name);
                string dp = Path.Combine(dir.DestDir, s.Name);

                if (s.IsLink)
                {
                    using var rewrite = local.Clock?.Time(Phase.Links);
                    string expectedTarget = ResolveMappedLinkTarget(sp, s.IsDir, map);
                    bool expectedJunction = IsJunction(sp, s.IsDir);
                    if (hadDest && dst.IsLink && dst.IsDir == s.IsDir &&
                        string.Equals(ReadLinkTarget(dp, dst.IsDir), expectedTarget, win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                        IsJunction(dp, dst.IsDir) == expectedJunction)
                    {
                        Interlocked.Increment(ref unchangedLinks);
                        continue;
                    }
                    if (hadDest) RemoveExisting(local.Clock, dp, dst.IsDir, dst.IsLink, countDeleted: false);
                    CreateLink(dp, expectedTarget, s.IsDir, expectedJunction);
                    local.Links++;
                    continue;
                }

                if (s.IsDir)
                {
                    if (dirty != null && hadDest && dst.IsDir && !dst.IsLink) continue;
                    string? lsp = win ? dir.LongSourceDir + "\\" + s.Name : null;
                    string? ldp = win ? dir.LongDestDir + "\\" + s.Name : null;
                    if (hadDest && (!dst.IsDir || dst.IsLink))
                    {
                        RemoveExisting(local.Clock, dp, dst.IsDir, dst.IsLink, countDeleted: false);
                        hadDest = false;
                    }
                    if (!hadDest)
                    {
                        using var create = local.Clock?.Time(Phase.Creation);
                        if (win) Native.NewDirectoryLong(ldp!);
                        else Native.NewDirectory(dp);
                        Interlocked.Increment(ref totalDirectories);
                    }
                    Interlocked.Increment(ref pending);
                    dirQueue.Enqueue((new(sp, dp, lsp, ldp), null, null, true));
                    ready.Release();
                    continue;
                }

                // Regular file
                if (o.CompareContents && sameId && hadDest && !dst.IsDir && !dst.IsLink && dst.Length == s.Length &&
                    (!o.PreserveTimestamps || (win ? dst.FileTimeUtc == s.FileTimeUtc : dst.LastWriteUtc == s.LastWriteUtc)) &&
                    SameContents(sp, dp, s.Length, local.Clock, cts.Token))
                {
                    local.Unchanged++;
                    continue;
                }
                if (hadDest) RemoveExisting(local.Clock, dp, dst.IsDir, dst.IsLink, countDeleted: false);
                var meta = new FileMeta(win ? Native.LongPath(sp) : sp, win ? Native.LongPath(dp) : dp, s.Length, s.FileTimeUtc, s.LastWriteUtc, s.IsSparse);
                CopyEntry(meta, cluster, o, ref buffer, local, cts.Token);
            }

            // Delete stale destination entries no longer present in source.
            foreach (var stale in destEntries)
            {
                cts.Token.ThrowIfCancellationRequested();
                string dp = Path.Combine(dir.DestDir, stale.Key);
                RemoveExisting(local.Clock, dp, stale.Value.IsDir, stale.Value.IsLink, countDeleted: true);
            }
        }

        void RemoveExisting(Meter? clock, string path, bool isDir, bool isLink, bool countDeleted)
        {
            using var deletion = clock?.Time(Phase.Deletion);
            if (isDir && !isLink)
            {
                DeleteTreeCore(path, 1, cts.Token);
                if (countDeleted) Interlocked.Increment(ref deletedDirs);
            }
            else
            {
                DeleteSingleEntry(path, isDir);
                if (countDeleted) Interlocked.Increment(ref deletedFiles);
            }
        }
    }

    private static void CopyEntry(in FileMeta meta, uint cluster, CloneOptions o, ref byte[]? buffer, Totals local, CancellationToken ct)
    {
        var report = OperatingSystem.IsWindows()
            ? CopyFileWindows(meta.SourcePath, meta.DestPath, meta.Length, meta.FileTimeUtc, meta.IsSparse, cluster, o, ref buffer, verifyExactSize: false, local.Clock, ct)
            : CopyFilePortable(meta.SourcePath, meta.DestPath, meta.LastWriteUtc, o,
                buffer ??= RentPortableBuffer(o), local.Clock, ct, cluster);
        local.Add(report);
    }

    private static CloneReport CopyFileWindows(string longSrc, string longDest, long hintSize, long fileTimeUtc,
        bool isSparse, uint cluster, CloneOptions options, ref byte[]? buffer, bool verifyExactSize, Meter? meter, CancellationToken ct,
        ManifestCopyWorker? track = null, FileAttributes? restore = null)
    {
        ct.ThrowIfCancellationRequested();
        FileAttributes sourceFlags = default;
        using var input = restore == null ? Native.OpenRead(longSrc) : Native.OpenStoreFile(longSrc, false, out sourceFlags);
        bool buffered = false;
        if (restore != null)
        {
            // An exclusive regular-file read of length + 1 checks EOF before creating any target.
            // A short read takes the original length-checked loop, including for non-local filesystems.
            if (hintSize >= 0 && hintSize < Math.Min(InitialWorkerBufferBytes, options.CopyBufferBytes) &&
                (cluster == 0 || hintSize < Math.Max((long)cluster, options.SmallFileBytes)))
            {
                EnsureBuffer(ref buffer, hintSize + 1, options.CopyBufferBytes);
                int read = Native.ReadSequential(input, buffer!, (int)hintSize + 1);
                buffered = read == hintSize;
                if (!buffered) Native.SeekBegin(input, 0);
            }
            if (!buffered && Native.GetFileSize(input) != hintSize) throw new InvalidDataException("Invalid source length: " + longSrc);
            if (track != null) track.SourceReadOnly = sourceFlags.HasFlag(FileAttributes.ReadOnly);
        }
        SafeFileHandle output;
        using (meter?.Time(Phase.Creation)) output = restore == null
            ? Native.CreateNewWrite(longDest) : Native.OpenStoreFile(longDest, create: true);
        try
        {
            using (output)
            {
                if (track != null) track.DestinationId = Native.TryFileIdentity(output);
                if (buffered)
                {
                    Native.WriteSequential(output, buffer!, (int)hintSize);
                    Native.SetLastWriteTime(output, fileTimeUtc, restore);
                    return new(1, 0, 0, 0, hintSize, 0);
                }
                return CopyContentsWindows(input, output, hintSize, fileTimeUtc, isSparse, cluster, options, ref buffer,
                    verifyExactSize, meter, ct, restore: restore);
            }
        }
        catch
        {
            try { Native.DeleteEntryWindows(longDest, isDirectory: false); } catch { }
            throw;
        }
    }

    private static CloneReport CopyContentsWindows(SafeFileHandle input, SafeFileHandle output, long hintSize, long fileTimeUtc,
        bool isSparse, uint cluster, CloneOptions options, ref byte[]? buffer, bool verifyExactSize, Meter? meter, CancellationToken ct,
        TreeEntry? captured = null, FileAttributes? restore = null)
    {
        long cloneThreshold = cluster == 0 ? long.MaxValue : Math.Max((long)cluster, options.SmallFileBytes);
        long size = hintSize;
        long cloned = 0, limit = 0;
        // Manifest restores checked the length on this same handle before creating the destination.
        if (restore == null && (verifyExactSize || hintSize >= cloneThreshold || hintSize >= LargeCopyPreallocThreshold))
            size = Native.GetFileSize(input);
        if (captured != null && size != captured.Length)
            throw new IOException("Source length changed during checkpoint: " + captured.RelativePath);

        // Staging restores the timestamp together with the read-only flag after verifying the copy.
        bool restoreTime = captured == null && options.PreserveTimestamps;
        if (size == 0)
        {
            if (restoreTime)
                using (meter?.Time(Phase.Timestamps)) Native.SetLastWriteTime(output, fileTimeUtc, restore);
            return new(1, 0, 0, 0, 0, 0);
        }

        if (size >= cloneThreshold)
        {
            using (meter?.Time(Phase.BlockClone))
            {
                if (isSparse) Native.TrySetSparse(output);
                long aligned = size - size % cluster;
                Native.SetEndOfFile(output, size);
                try
                {
                    Native.CloneRanges(input, output, aligned, ct,
                        atomicSource: options.AtomicSourceClone, flushSource: options.FlushSourceBeforeClone);
                    cloned = aligned;
                }
                catch (Win32Exception e) when (e.NativeErrorCode is 50 or 87)
                {
                    // ReFS/WinBtrfs reject extent cloning with 50/87 when integrity stream settings differ.
                    // Lazily sync integrity at zero size and retry once (zero overhead on normal files).
                    bool synced = Native.TrySyncIntegrityInformation(input, output);
                    if (synced)
                    {
                        Native.SetEndOfFile(output, size);
                        try
                        {
                            Native.CloneRanges(input, output, aligned, ct,
                                atomicSource: options.AtomicSourceClone, flushSource: options.FlushSourceBeforeClone);
                            cloned = aligned;
                        }
                        catch (Win32Exception retry) when (options.Mode == CloneMode.Auto && retry.NativeErrorCode is 1 or 17 or 50 or 87 or 347)
                        {
                            Native.SetEndOfFile(output, 0);
                            limit = retry.NativeErrorCode == 347 ? 1 : 0;
                        }
                    }
                    else if (options.Mode == CloneMode.Auto)
                    {
                        Native.SetEndOfFile(output, 0);
                    }
                    else throw;
                }
                catch (Win32Exception e) when (options.Mode == CloneMode.Auto && e.NativeErrorCode is 1 or 17 or 347)
                {
                    // Drop partial references before bytewise retry.
                    Native.SetEndOfFile(output, 0);
                    limit = e.NativeErrorCode == 347 ? 1 : 0;
                }
            }
            if (cloned < size)
            {
                using var copy = meter?.Time(Phase.PhysicalCopy);
                EnsureBuffer(ref buffer, size - cloned, options.CopyBufferBytes);
                if (cloned == 0 && isSparse && size >= LargeCopyPreallocThreshold &&
                    Native.TryCopySparseWindows(input, output, size, buffer!, ct))
                {
                    // Preserved sparse holes on physical fallback without reading/writing zeroed holes.
                }
                else
                {
                    if (cloned > 0)
                    {
                        Native.SeekBegin(input, cloned);
                        Native.SeekBegin(output, cloned);
                    }
                    CopyRemainingWindows(input, output, cloned, size, buffer!, ct);
                }
            }
        }
        else if (!verifyExactSize && hintSize < Math.Min(InitialWorkerBufferBytes, options.CopyBufferBytes))
        {
            using var copy = meter?.Time(Phase.PhysicalCopy);
            // Fast path for sub-cluster / small files: single ReadFile with +1 byte checks exact EOF without GetFileSizeEx.
            EnsureBuffer(ref buffer, hintSize + 1, options.CopyBufferBytes);
            int want = (int)hintSize + 1;
            int read = Native.ReadSequential(input, buffer!, want);
            if (read == hintSize)
            {
                Native.WriteSequential(output, buffer!, read);
                size = read;
            }
            else if (read < hintSize)
            {
                if (read > 0) Native.WriteSequential(output, buffer!, read);
                long total = read;
                while (total < hintSize)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = Native.ReadSequential(input, buffer!, (int)(hintSize - total));
                    if (n == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                    Native.WriteSequential(output, buffer!, n);
                    total += n;
                }
                size = total;
            }
            else
            {
                // File grew concurrently after enumeration; finish copying the full live stream.
                Native.WriteSequential(output, buffer!, read);
                long total = read;
                EnsureBuffer(ref buffer, options.CopyBufferBytes, options.CopyBufferBytes);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = Native.ReadSequential(input, buffer!, buffer!.Length);
                    if (n == 0) break;
                    Native.WriteSequential(output, buffer!, n);
                    total += n;
                }
                size = total;
            }
        }
        else
        {
            using var copy = meter?.Time(Phase.PhysicalCopy);
            EnsureBuffer(ref buffer, size, options.CopyBufferBytes);
            if (isSparse && size >= LargeCopyPreallocThreshold &&
                Native.TryCopySparseWindows(input, output, size, buffer!, ct))
            {
                // Preserved sparse holes on physical copy without materializing unallocated zeros.
            }
            else
            {
                if (size >= LargeCopyPreallocThreshold) Native.TrySetAllocationSize(output, size);
                CopyRemainingWindows(input, output, 0, size, buffer!, ct);
            }
        }

        if (restoreTime)
            using (meter?.Time(Phase.Timestamps)) Native.SetLastWriteTime(output, fileTimeUtc, restore);
        return new(1, 0, 0, cloned, size - cloned, limit);
    }

    private static void EnsureBuffer(ref byte[]? buffer, long needed, int maxBytes)
    {
        int target = (int)Math.Min(maxBytes, Math.Max(InitialWorkerBufferBytes, needed));
        if (buffer is not null && buffer.Length >= target) return;
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(target);
    }

    private static void CopyRemainingWindows(SafeFileHandle input, SafeFileHandle output, long offset, long size, byte[] buffer, CancellationToken ct)
    {
        while (offset < size)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, size - offset);
            int read = Native.ReadSequential(input, buffer, want);
            if (read == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
            Native.WriteSequential(output, buffer, read);
            offset += read;
        }
    }

    private static byte[] RentPortableBuffer(CloneOptions options) =>
        ArrayPool<byte>.Shared.Rent(Math.Min(InitialWorkerBufferBytes, options.CopyBufferBytes));

    private static CloneReport CopyFilePortable(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, byte[]? workerBuffer, Meter? meter, CancellationToken ct, uint cluster = 0)
    {
        if (cluster > 0 && options.Mode != CloneMode.PhysicalCopy && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
            return CopyFileUnix(src, dest, lastWriteUtc, options, cluster, workerBuffer, meter, ct);
        return CopyFilePhysicalPortable(src, dest, lastWriteUtc, options, workerBuffer, meter, ct);
    }

    private static CloneReport CopyFilePhysicalPortable(string src, string dest, DateTime lastWriteUtc,
        CloneOptions options, byte[]? workerBuffer, Meter? meter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read);
        SafeFileHandle output;
        using (meter?.Time(Phase.Creation)) output = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using (output)
            {
                long size = RandomAccess.GetLength(input);
                if (size > 0)
                {
                    using (meter?.Time(Phase.PhysicalCopy))
                    {
                        byte[]? rented = null;
                        var buffer = workerBuffer ?? (rented = ArrayPool<byte>.Shared.Rent((int)Math.Min(options.CopyBufferBytes, size)));
                        // ArrayPool may return a larger bucket than requested. Honor the configured transfer size.
                        int chunk = Math.Min(buffer.Length, options.CopyBufferBytes);
                        try
                        {
                            long offset = 0;
                            while (offset < size)
                            {
                                ct.ThrowIfCancellationRequested();
                                int count = RandomAccess.Read(input, buffer.AsSpan(0, (int)Math.Min(chunk, size - offset)), offset);
                                if (count == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                                RandomAccess.Write(output, buffer.AsSpan(0, count), offset);
                                offset += count;
                            }
                        }
                        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
                    }
                }
                using (meter?.Time(Phase.Timestamps))
                {
                    if (options.PreserveTimestamps) File.SetLastWriteTimeUtc(output, lastWriteUtc);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(output, File.GetUnixFileMode(input));
                }
                return new(1, 0, 0, 0, size, 0);
            }
        }
        catch { File.Delete(dest); throw; }
    }

    private static (string Source, string Destination, CloneOptions Options) Prepare(string source, string destination, CloneOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new();
        if (!Enum.IsDefined(options.Mode) || options.SmallFileBytes < 0 || options.MaxParallelism < 1 || options.CopyBufferBytes < 4096)
            throw new ArgumentOutOfRangeException(nameof(options));
        ArgumentNullException.ThrowIfNull(options.Include);
        ArgumentNullException.ThrowIfNull(options.Exclude);
        var src = Full(source); var dest = Full(destination);
        var parent = Path.GetDirectoryName(dest) ?? throw new IOException("Cannot use a filesystem root as the destination.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        NoLinks(src); NoLinks(parent);
        return (src, dest, options);
    }

    internal static void ValidateNonOverlapping(string src, string dest)
    {
        if (Within(dest, src) || Within(src, dest) || OperatingSystem.IsWindows() && Native.ParentInsideSource(src, Path.GetDirectoryName(dest)!))
            throw new IOException("Source and destination trees must not overlap.");
    }

    private static LinkMapping ResolveLinkMapping(string src, string dest, CloneOptions o)
    {
        var map = o.Links is null ? new LinkMapping(src, dest) : new LinkMapping(Full(o.Links.SourceRoot), Full(o.Links.DestinationRoot));
        if (!Within(src, map.SourceRoot)) throw new ArgumentException("The link mapping must include the source tree.", nameof(o));
        return map;
    }

    private static uint Cluster(string src, string dest, CloneMode mode)
    {
        if (mode == CloneMode.PhysicalCopy) return 0;
        var from = Probe(src);
        string? destinationReason = null;
        if (from.SupportsBlockCloning)
        {
            var to = Probe(Path.GetDirectoryName(dest)!);
            destinationReason = to.UnavailableReason;
            if (to.SupportsBlockCloning && from.VolumeId is not null && StringComparer.OrdinalIgnoreCase.Equals(from.VolumeId, to.VolumeId)) return from.ClusterBytes;
        }
        if (mode == CloneMode.RequireBlockClone)
            throw new NotSupportedException(from.UnavailableReason ?? destinationReason ??
                (OperatingSystem.IsWindows() ? "Source and destination must be on the same block-clone-capable ReFS volume."
                    : "Source and destination must be on the same block-clone-capable filesystem."));
        return 0;
    }

    private static void ThrowIfFailed(ConcurrentQueue<Exception> errors, CancellationToken ct)
    {
        if (errors.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }
        var list = errors.ToArray();
        if (ct.IsCancellationRequested && list.All(e => e is OperationCanceledException))
            ct.ThrowIfCancellationRequested();
        var real = list.Where(e => e is not OperationCanceledException).ToArray();
        if (real.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(real[0]);
        if (real.Length > 1) throw new AggregateException(real);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(list[0]);
    }

    private sealed class Totals
    {
        private long files, cloned, copied, limit;
        internal long Links, Unchanged;
        internal long Limit => limit;
        internal Meter? Clock;
        internal long SnapshotOnly;
        internal void Add(CloneReport r) { SnapshotOnly += r.SnapshotEntries; files += r.Files; Links += r.Links; cloned += r.ClonedBytes; copied += r.CopiedBytes; limit += r.ReferenceLimitFallbacks; }
        internal CloneReport Report(long dirs) => new(files, dirs, Links, cloned, copied, limit) { SnapshotEntries = SnapshotOnly };
    }
}
