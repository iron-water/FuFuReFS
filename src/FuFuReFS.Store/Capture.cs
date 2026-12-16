namespace FuFuReFS.Store;

internal sealed record CaptureResult(Revision Revision, DirectoryIndex Index, Checkpoint Report, byte[] ManifestDigest,
    bool SimpleWindow);

public sealed partial class SnapshotStore
{
    internal EntryPolicy PolicyOf(string path)
    {
        if (Options.Policy == null) return EntryPolicy.Track;
        EntryPolicy result = EntryPolicy.Track;
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var policy = Options.Policy(current);
            if (!Enum.IsDefined(policy)) throw new InvalidDataException("Unknown path policy.");
            if (policy == EntryPolicy.Exclude) return policy;
            if (policy == EntryPolicy.SnapshotOnly) result = policy;
        }
        return result;
    }

    private sealed record Delta(GenerationId Id, Guid? RootId, UsnCursor? Cursor, List<Item> Updates,
        HashSet<string> Removed, bool Incremental, int Records, bool Overflow, string? Reason,
        int HashedFiles, int ReusedHashes, int ScannedDirectories)
    {
        internal bool SimpleWindow { get; init; }
    }

    // Find the stable enumeration frontier before walking any path. A moved directory and all its old
    // descendants are handled by their nearest stable parent, even if a child also has a data record.
    private sealed class Frontier
    {
        internal readonly HashSet<string> Rescan = new(ReFS.PathComparer);
        internal readonly HashSet<string> DirtyFiles = new(ReFS.PathComparer);
        internal readonly HashSet<Guid> DirtyIds = [];
        internal readonly HashSet<Guid> Moved = [];
        private readonly HashSet<Guid> renamed = [];
        private readonly HashSet<Guid> replaced = [];
        internal bool SimpleWindow = true;
        private readonly HashSet<string> unstable = new(ReFS.PathComparer);

        private bool BelowMove(string? path)
        {
            for (; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                if (unstable.Contains(path)) return true;
            return false;
        }

        internal bool Relocated(Guid id, string prior) => !replaced.Contains(id) &&
            (renamed.Contains(id) || unstable.Count != 0 && BelowMove(Path.GetDirectoryName(prior)));

        internal int Read(string root, Guid rootId, DirectoryIndex index, ChangeJournal journal, UsnCursor since, CancellationToken ct,
            StoreOptions options, RecycleProof? recycling, HashSet<Guid>? restored)
        {
            int records = journal.Read(since, (c, _) =>
            {
                string? parent = c.ParentId == rootId ? "" : index.Names.GetValueOrDefault(c.ParentId);
                string? prior = index.Names.GetValueOrDefault(c.FileId);
                if (prior == null && parent == null && c.FileId != rootId) return;
                if (c.FileId == rootId || !RecycleProof.IsFileEdit(c)) SimpleWindow = false;
                if (recycling != null)
                {
                    if (c.FileId == rootId) { RecycleProof.CheckRootMove(c); return; }
                    RecycleProof.CheckChange(c);
                    if (prior != null) recycling.InvalidateLaterEdit(prior);
                    if (parent == null && prior != null && (c.Reason & ChangeJournal.NamespaceChange) == 0)
                        throw new InvalidDataException("File left the workspace during the lease.");
                }
                bool structural = (c.Reason & ChangeJournal.NamespaceChange) != 0;
                if ((c.Reason & (0x10000 | 0x100000)) != 0 || (structural && c.FileId == rootId))
                    throw new InvalidDataException("Root, reparse or hard-link topology changed.");
                if (c.FileId == rootId) return;
                bool directory = c.Attributes.HasFlag(FileAttributes.Directory) || prior != null && index.Items[prior].Entry.Kind == EntryKind.Directory;
                // An identity-checked inverse rename restores the old path. Keep descendant USNs
                // and both parent rescans, but do not invalidate every clean child below this ID.
                // Only identities in this index can ever reuse an old hash or a moved subtree.
                // Bound memory by this tree, not the number of short-lived names on the volume.
                if (prior != null && structural)
                {
                    if ((c.Reason & 0x3000) != 0) renamed.Add(c.FileId);
                    if ((c.Reason & 0x0300) != 0) replaced.Add(c.FileId);
                }
                if (prior != null && directory && structural && restored?.Contains(c.FileId) != true)
                {
                    Moved.Add(c.FileId);
                    unstable.Add(prior);
                }
                if (prior != null && !directory) DirtyIds.Add(c.FileId);
                var previous = prior == null ? null : Path.GetDirectoryName(prior);
                if (structural || directory || prior == null || !ReFS.PathComparer.Equals(parent, previous))
                {
                    if (parent != null) Rescan.Add(parent);
                    if (previous != null) Rescan.Add(previous);
                }
                else DirtyFiles.Add(prior);
            }, ct, options.JournalScanLimit);
            SimpleWindow &= Rescan.Count == 0;
            Rescan.RemoveWhere(BelowMove);
            DirtyFiles.RemoveWhere(p => BelowMove(p) || Rescan.Contains(Path.GetDirectoryName(p)!));
            // Many independent identity opens within a single hot directory cost more than one
            // FILE_ID_EXTD_DIR_INFO walk. For ordinary scans restrict coalescing to pure file edits
            // without policy callbacks: never broaden the caller's policy evaluation footprint.
            if (DirtyFiles.Count >= 32 && (recycling != null || SimpleWindow && options.Policy == null))
            {
                foreach (var group in DirtyFiles.GroupBy(p => Path.GetDirectoryName(p)!, ReFS.PathComparer))
                {
                    int count = group.Count();
                    if (count >= 32 && count >= index.Children[group.Key].Count / 2) Rescan.Add(group.Key);
                }
                DirtyFiles.RemoveWhere(p => Rescan.Contains(Path.GetDirectoryName(p)!));
            }
            var check = new HashSet<string>(Rescan, ReFS.PathComparer);
            foreach (var file in DirtyFiles) check.Add(Path.GetDirectoryName(file)!);
            foreach (var p in check)
            {
                var path = Path.Combine(root, p);
                ReFS.NoLinks(path);
                if (Identity(path) != (p.Length == 0 ? rootId : index.Items[p].Entry.FileId))
                    throw new InvalidDataException("Directory identity changed outside the journal frontier.");
            }
            return records;
        }
    }

    private const int HashBatchSize = 256;
    private readonly record struct PendingFile(string Path, DirectoryIdentities.Entry Info, EntryPolicy Policy,
        Item? Old, Item? Prior);

    private Delta Scan(string root, Revision? previous, DirectoryIndex index, CancellationToken ct, ParallelCapture? parallel = null)
    {
        using var meter = Measure(StorePhase.Scan);
        return ScanCore(root, previous, index, ct, meter, parallel);
    }

    private Delta ScanCore(string root, Revision? previous, DirectoryIndex index, CancellationToken ct,
        PhaseMeter? meter, ParallelCapture? parallel, string? forceScan = null, RecycleProof? recycling = null,
        HashSet<Guid>? restored = null)
    {
        ct.ThrowIfCancellationRequested();
        ReFS.NoLinks(root);
        var rootId = Identity(root);
        var priorRoot = previous?.Fork?.RootId ?? previous?.RootId;
        var priorCursor = previous?.Fork?.Cursor ?? previous?.Cursor;
        bool overflow = false, incremental = false;
        int records = 0, hashed = 0, reused = 0, scanned = 0;
        string? reason = forceScan;
        var frontier = new Frontier();
        UsnCursor? next = null;
        try
        {
            using var journal = new ChangeJournal(ReFS.Probe(root), Options.UseJournalNames);
            next = journal.Cursor;
            if (reason == null && rootId.HasValue && previous != null && priorRoot == rootId && priorCursor is { } since && !index.Ambiguous)
            {
                recycling?.SeedFrontier(frontier.DirtyFiles, frontier.DirtyIds, ct);
                records = frontier.Read(root, rootId.Value, index, journal, since, ct, Options, recycling, restored);
                recycling?.FenceCheckpoint(journal, ct);
                incremental = true;
                if (previous.PolicyVersion != Options.PolicyVersion) reason = "Path policy changed.";
            }
            else reason ??= "Initial scan, changed root or ambiguous identity.";
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            reason = e.Message;
            overflow = e is JournalGapException;
        }
        // An identity mismatch can restart the scan. Charge both attempts to the same phase.
        if (meter != null)
        {
            meter.JournalRecords += records;
            meter.FallbackReason = reason;
        }
        // A returned directory cannot fall back to a scan: metadata alone cannot rule out streams,
        // hard links, security changes or edits hidden by a gap, even with TrustMetadataOnRescan.
        if (recycling != null && (!incremental || reason != null))
            throw new InvalidDataException(reason ?? "Lost the recycle journal.");
        bool trust = incremental || Options.TrustMetadataOnRescan && !index.Ambiguous && rootId.HasValue && priorRoot == rootId;
        incremental &= reason == null;
        var id = GenerationId.New();
        var updates = new List<Item>();
        List<PendingFile>? pending = null;
        (string Digest, UnixFileMode? Mode)[]? hashes = null;
        int parallelism = Options.CloneOptions.MaxParallelism;
        var missing = new HashSet<string>(ReFS.PathComparer);
        var stack = new Stack<(string Path, bool Recursive)>();
        var removedDirectories = new Stack<string>();
        List<(string From, string To, Guid Id)>? moves = null;
        if (!incremental) stack.Push(("", true));
        else
        {
            foreach (var directory in frontier.Rescan) stack.Push((directory, false));
            foreach (var path in frontier.DirtyFiles)
            {
                var old = index.Items[path];
                var full = Path.Combine(root, path);
                if (recycling?.Captured(path) is { } captured && Identity(full) == captured.Entry.FileId)
                {
                    // This exact ID was hashed and staged at checkpoint; the journal rules out later writes.
                    reused++;
                    if (old != captured) updates.Add(captured);
                    continue;
                }
                var info = new FileInfo(full);
                if (old.Entry.Kind != EntryKind.File || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    Identity(full) != old.Entry.FileId) return ScanCore(root, previous, index, ct, meter, parallel, "Entry identity changed.", recycling);
                Record(path, new(info.Name, info.Attributes, old.Entry.FileId, info.Length, info.LastWriteTimeUtc.Ticks), old.Policy, old);
            }
        }
        while (stack.TryPop(out var visit))
        {
            ct.ThrowIfCancellationRequested();
            var directory = visit.Path;
            string full = Path.Combine(root, directory);
            scanned++;
            if (index.Children.TryGetValue(directory, out var children)) missing.UnionWith(children);
            DirectoryIdentities.Visit(full, info =>
            {
                string relative = Path.Combine(directory, info.Name);
                var policy = PolicyOf(relative);
                if (recycling != null && (info.Link || info.Id == null || policy == EntryPolicy.Exclude ||
                    ReFS.CheckedRelative(relative) != relative))
                    throw new InvalidDataException("Unsupported returned entry: " + relative);
                if (policy == EntryPolicy.Exclude) return;
                index.Items.TryGetValue(relative, out var old);
                if (old != null) missing.Remove(relative);
                if (info.Directory)
                {
                    if (recycling != null && restored == null && !visit.Recursive && old == null && info.Id is Guid id &&
                        frontier.Moved.Contains(id) && index.Names.TryGetValue(id, out var original) &&
                        frontier.Rescan.Contains(Path.GetDirectoryName(original)!) && recycling.Target(relative) == null &&
                        recycling.Target(original)?.Entry.Kind == EntryKind.Directory)
                    {
                        (moves ??= []).Add((relative, original, id));
                        return; // Never return a partial delta. Replay below, even if the move is blocked.
                    }
                    if (visit.Recursive || old?.Entry.Kind != EntryKind.Directory || old.Path != relative || old.Entry.FileId != info.Id ||
                        info.Id is Guid moved && frontier.Moved.Contains(moved)) stack.Push((relative, true));
                }
                else if (old?.Entry.Kind == EntryKind.Directory) removedDirectories.Push(old.Path);
                Record(relative, info, policy, old);
            }, ct, rejectLinks: true);
            if (children != null)
                foreach (var child in children)
                    if (missing.Contains(child) && index.Items[child].Entry.Kind == EntryKind.Directory) removedDirectories.Push(child);
        }
        if (moves != null)
        {
            var undone = UndoDirectoryMoves(root, moves, ct);
            var complete = ScanCore(root, previous, index, ct, meter, null, recycling: recycling, restored: undone);
            return complete with { ScannedDirectories = scanned + complete.ScannedDirectories };
        }
        FlushHashes();
        while (removedDirectories.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!index.Children.TryGetValue(dir, out var children)) continue;
            foreach (var child in children)
                if (missing.Add(child) && index.Items[child].Entry.Kind == EntryKind.Directory) removedDirectories.Push(child);
        }
        return new(id, rootId, next, updates, missing, incremental, records, overflow, reason, hashed, reused, scanned)
            { SimpleWindow = incremental && frontier.SimpleWindow };

        // An ID only proves a rename under an unbroken journal window. Never guess from equal bytes.
        Guid LogicalIdentity(DirectoryIdentities.Entry info, Item? old, EntryKind kind)
        {
            if (incremental && info.Id is Guid physical && old?.Entry.FileId != physical &&
                index.Names.TryGetValue(physical, out var from) && frontier.Relocated(physical, from) &&
                index.Items[from] is { } moved && moved.Entry.Kind == kind)
                return moved.Identity;
            // A new file may occupy the old name, even below a directory replaced in the same window.
            if (old?.Entry.Kind != kind || incremental && old.Entry.FileId is Guid priorId && priorId != info.Id &&
                frontier.Relocated(priorId, old.Path)) return Guid.NewGuid();
            return old.LogicalId;
        }

        void Record(string path, DirectoryIdentities.Entry info, EntryPolicy policy, Item? old)
        {
            if (info.Directory || info.Link)
            {
                var entry = info.Link ? ReFS.CaptureLink(root, path, info.Attributes.HasFlag(FileAttributes.Directory), info.Id) :
                    new TreeEntry(path, EntryKind.Directory, FileId: info.Id);
                var item = new Item(entry with { SnapshotOnly = policy == EntryPolicy.SnapshotOnly }, null, info.Attributes, policy)
                    { LogicalId = LogicalIdentity(info, old, entry.Kind) };
                if (old != item) updates.Add(item);
                return;
            }
            if (recycling?.Captured(path) is { } saved && saved.Path == path && saved.Entry.FileId == info.Id &&
                saved.Entry.Length == info.Length && saved.Entry.LastWriteUtcTicks == info.UtcTicks && saved.Attributes == info.Attributes)
            {
                reused++;
                if (old != saved) updates.Add(saved);
                return;
            }
            Item? prior = old;
            if (!index.Ambiguous && info.Id is Guid identity && old?.Entry.FileId != identity &&
                index.Names.TryGetValue(identity, out var source)) prior = index.Items[source];
            var file = new PendingFile(path, info, policy, old, prior);
            if (trust && info.Id is Guid key && !frontier.DirtyIds.Contains(key) && prior?.Entry.Kind == EntryKind.File &&
                prior.Entry.FileId == key && prior.Entry.Length == info.Length && prior.Entry.LastWriteUtcTicks == info.UtcTicks)
            {
                reused++;
                AddFile(file, (prior.Entry.Sha256!, prior.Entry.Mode));
                return;
            }
            // Unrecognized identities and scratch files will be unlinked from the private copy, not
            // published. Do not hash potentially huge transient data just to throw it away.
            if (recycling != null && !recycling.CanRetain(path, info))
            {
                updates.Add(new(new TreeEntry(path, EntryKind.File, info.Length, info.UtcTicks, info.Id), null, info.Attributes, policy));
                return;
            }
            hashed++;
            if (parallelism == 1 || incremental && frontier.Rescan.Count == 0 && frontier.DirtyFiles.Count == 1)
            {
                AddFile(file, Hash(file, meter));
                return;
            }
            (pending ??= []).Add(file);
            if (pending.Count == HashBatchSize) FlushHashes();
        }

        (string Digest, UnixFileMode? Mode) Hash(PendingFile file, FileMeter? worker)
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.Combine(root, file.Path);
            // The directory walk can be a batch behind. Validate the live path again before reading it.
            if (!OperatingSystem.IsWindows()) ReFS.NoLinks(full);
            long start = worker == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            using var handle = OperatingSystem.IsWindows() ? Native.OpenStoreFile(Native.LongPath(full)) : null;
            if (handle != null && file.Info.Length is >= 0 and < SmallHashLimit)
            {
                if (file.Info.Id is Guid identity && Native.TryFileIdentity(handle) != identity)
                    throw new IOException("Source replaced during scan: " + file.Path);
                string small = ReFS.HashSmallPayload(handle, (int)file.Info.Length, ct);
                worker?.Hashed(start, file.Info.Length);
                return (small, null);
            }
            using var input = handle == null ? new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1)
                : new FileStream(handle, FileAccess.Read, 1);
            if (file.Info.Id is Guid expected && Native.TryFileIdentity(input.SafeFileHandle) != expected)
                throw new IOException("Source replaced during scan: " + file.Path);
            // A single dirty file cannot use file-level parallelism. Overlap its two required reads.
            // Structural edits are eligible only when the final batch has just one hash; never nest parallel batches.
            if (parallel != null && incremental && hashed == 1 && file.Info.Id.HasValue &&
                file.Info.Length >= 8L * 1024 * 1024 && file.Info.Length <= Options.MaxLogicalBytes &&
                parallel.TryPrepare(id, file, input, root, worker, ct) is { } result) return (result, null);
            string digest = ReFS.HashFile(input, ct, out long bytes, HashBufferSize(file.Info.Length));
            worker?.Hashed(start, bytes);
            if (bytes != file.Info.Length) throw new IOException("Source length changed during scan: " + file.Path);
            return (digest, OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(input.SafeFileHandle));
        }

        void FlushHashes()
        {
            if (pending == null || pending.Count == 0) return;
            // Two or three large files can occupy separate hash workers. Keep small tails inline
            // and leave the single-file clone/readback overlap to TryPrepare.
            if (pending.Count == 1 || pending.Count < 4 && pending.Count(p => p.Info.Length >= (1L << 20)) < 2)
            {
                foreach (var file in pending) AddFile(file, Hash(file, meter));
                pending.Clear();
                return;
            }
            // Workers read a fixed batch and own separate result slots. Policy, indices and counters stay on the caller.
            hashes ??= new (string, UnixFileMode?)[HashBatchSize];
            try
            {
                int workers = parallelism - (parallel?.BackgroundWorkers ?? 0);
                Parallel.For(0, pending.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                    () => meter == null ? null : new FileMeter(),
                    (i, _, worker) => { hashes[i] = Hash(pending[i], worker); return worker; },
                    worker => meter?.AddWorker(worker!));
            }
            catch (AggregateException error) when (error.InnerExceptions.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
            }
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < pending.Count; i++) AddFile(pending[i], hashes[i]);
            // An initial scan appends one new item per hash. Only overlap long, journal-backed imports.
            if (previous == null && next.HasValue && rootId.HasValue && pending.Count == HashBatchSize && hashed >= 4 * HashBatchSize)
                parallel?.Offer(id, root, updates, ct);
            pending.Clear();
        }

        void AddFile(PendingFile file, (string Digest, UnixFileMode? Mode) result)
        {
            var (path, info, policy, old, prior) = file;
            if (prior?.Entry.Sha256 != result.Digest) prior = old?.Entry.Sha256 == result.Digest ? old : null;
            var entry = new TreeEntry(path, EntryKind.File, info.Length, info.UtcTicks, info.Id, result.Digest, Mode: result.Mode)
                { SnapshotOnly = policy == EntryPolicy.SnapshotOnly };
            var item = new Item(entry, prior?.Owner ?? id, info.Attributes, policy)
                { OwnerPath = prior?.SourcePath == path ? null : prior?.SourcePath, LogicalId = LogicalIdentity(info, old, EntryKind.File) };
            if (old != item) updates.Add(item);
        }
    }

    internal WorkspaceChanges Inspect(string root, Revision previous, DirectoryIndex index, CancellationToken ct)
    {
        var d = Scan(root, previous, index, ct);
        var changes = d.Removed.Select(path => new TreeChange(path, index.Items[path].Entry, null))
            .Concat(d.Updates.Where(i => !i.Same(index.Items.GetValueOrDefault(i.Path)))
                .Select(i => new TreeChange(i.Path, index.Items.GetValueOrDefault(i.Path)?.Entry, i.Entry)))
            .OrderBy(c => c.RelativePath, StringComparer.Ordinal).ToArray();
        return new(previous.Id, changes, d.Incremental, d.Records, d.Overflow, d.Reason);
    }

    internal CaptureResult Capture(string root, Revision? previous, DirectoryIndex? cache, CancellationToken ct,
        GenerationId? mergedParent = null, CommitMetadata? metadata = null)
    {
        var index = cache ?? new DirectoryIndex();
        int workers = Options.CloneOptions.MaxParallelism;
        // With quotas or policy callbacks retain the scan-before-writing contract, even on the first import.
        bool pipeline = previous == null && workers >= 6 && Options.Policy == null && Options.OwnerCapacity == 0 &&
            Options.MaxFiles == int.MaxValue && Options.MaxLogicalBytes == long.MaxValue;
        using var parallel = OperatingSystem.IsWindows() && !Options.ShareWholeFiles && (pipeline || previous != null && workers >= 2)
            ? new ParallelCapture(this) : null;
        var scan = Scan(root, previous, index, ct, parallel);
        var (id, rootId, next, updates, missing, incremental, records, _, reason, _, _, _) = scan;
        // Missing contains only old keys, with every surviving name removed under the store comparer.
        // When a large tree is entirely renamed/deleted, a new index is both cheaper and independent
        // of the old identity vector. Payload owners and logical history still point to the old tree.
        bool replaced = missing.Count >= HashBatchSize && missing.Count == index.Items.Count;
        bool emptyBase = replaced || index.Items.Count == 0;
        int changed = missing.Count + (emptyBase ? updates.Count : updates.Count(i => !i.Same(index.Items.GetValueOrDefault(i.Path))));
        // A current-only collection can compact the base of an already-open handle in another process.
        if (previous is { Depth: > 0 } && File.Exists(CutPath(previous.Id))) previous = ReadRevision(previous.Id);
        bool compact = previous == null || replaced || previous.Depth + 1 >= Options.CompactEvery;
        int shared = Options.OwnerCapacity == 0 ? 0 : ShareSmallFiles(root, id, updates, ct);
        if (emptyBase) index = new DirectoryIndex(updates.Count);
        else
        {
            foreach (string p in missing) index.Set(p, null);
            foreach (var i in updates) index.Set(i.Path, null);
        }
        bool inheritsEntries = index.Items.Count != 0;
        foreach (var i in updates) index.Set(i.Path, i);
        if (index.FileCount > Options.MaxFiles || index.Bytes > Options.MaxLogicalBytes)
            throw new NotSupportedException($"Checkpoint exceeds configured limits ({index.FileCount} files, {index.Bytes} bytes).");
        // A full index has unique names, so an in-place ordinal sort is sufficient. Deltas retain stable ordering.
        var entries = compact ? index.Items.Values.ToArray() : updates.OrderBy(i => i.Path, StringComparer.Ordinal).ToArray();
        if (compact) Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        var revision = new Revision(id, compact ? null : previous!.Id, compact ? 0 : previous!.Depth + 1,
            next, rootId, Options.PolicyVersion, entries,
            compact ? [] : missing.Order(StringComparer.Ordinal).ToArray(),
            previous == null ? [] : mergedParent is { } other && other != previous.Id ? [previous.Id, other] : [previous.Id], DateTime.UtcNow);
        // A full rewrite already carries the destination IDs, including a move of the entire tree.
        if (!compact && inheritsEntries && rootId.HasValue && (index.PendingIds != null || previous?.Fork != null))
            revision = revision with { RootId = null, Cursor = null, Fork = new(rootId.Value, next, index.PendingIds) };
        if (metadata != null) revision = revision with { Commit = metadata };
        index.PendingIds = null;
        if (pipeline) parallel?.FinishImport(root, index, rootId, next, ct);
        var digest = Save(revision, root, ct, parallel);
        if (Options.OwnerCapacity != 0) RememberSmallFiles(id, updates, ct);
        return new(revision, index, new(id, changed, incremental, records, reason)
            { SharedFiles = shared, HashedFiles = scan.HashedFiles, ReusedHashes = scan.ReusedHashes, ScannedDirectories = scan.ScannedDirectories },
            digest, scan.SimpleWindow);
    }
}
