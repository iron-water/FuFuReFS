using System.Diagnostics;

namespace FuFuReFS.Store;

public sealed record GcOptions
{
    /// <summary>Zero collects every eligible object. Otherwise stop at this logical size. If already
    /// within the target on entry, skip all work, including CurrentOnly and closed binding removal.</summary>
    public long BudgetBytes { get; init; }
    public bool KeepClosedWorkspaces { get; init; } = true;
    public TimeSpan MinimumAge { get; init; }
    public bool DryRun { get; init; }
    /// <summary>Keep data within this many generations of every protected root, including the root.</summary>
    public int KeepLast { get; init; } = 32;
    /// <summary>Additionally keep data younger than this age.</summary>
    public TimeSpan RetentionWindow { get; init; }
    /// <summary>Explicitly compact and truncate each head, pin and protected workspace, discarding earlier history.</summary>
    public bool CurrentOnly { get; init; }
    /// <summary>Soft time budget, checked between steps after a complete mark and scan. Zero disables it.
    /// An eligible call settles at least one step to allow progress even when the scan exceeds the budget.</summary>
    public TimeSpan TimeBudget { get; init; }
    /// <summary>Maximum logical steps per call (RetentionSteps + Deleted). A closed binding removal,
    /// manifest truncation, expiration or retired directory each count as one. Zero means unbounded.</summary>
    public int MaxDeletes { get; init; }
    /// <summary>Stop after reclaiming this many logical bytes. The last indivisible entry may exceed the limit.
    /// Zero disables the byte limit.</summary>
    public long MaxReclaimedBytes { get; init; }
    /// <summary>Offer retired generation directories to the deferred reclaim queue instead of deleting them
    /// inline. This reuses the workspace reclamation protocol: intent record, atomic rename and resumable
    /// sweep. Admission limits (MaxPendingReclaims, MaxPendingReclaimBytes) fall back to a synchronous delete.</summary>
    public bool DeferredRetire { get; init; }
}
public sealed record GcReport(int Removed, long ReclaimedBytes, long RemainingBytes, bool OverBudget)
{
    public int ExpiredSnapshots { get; init; }
    public int TruncatedSnapshots { get; init; }
    public int ClosedBindingsRemoved { get; init; }
    public int RetentionSteps => ClosedBindingsRemoved + ExpiredSnapshots + TruncatedSnapshots;
    public int PendingRetentionSteps { get; init; }
    /// <summary>Entries deleted in the sweep, excluding the preceding retention steps.</summary>
    public int Deleted { get; init; }
    /// <summary>Retired directories offered to the deferred reclaim queue. A dry run reports the directories
    /// it would offer; admission depends on the live queue and can fall back to a synchronous delete.</summary>
    public int DeferredRetires { get; init; }
    /// <summary>Eligible entries this call did not process, either left for a following call or preserved by
    /// the byte target. Zero means nothing eligible is known to remain.</summary>
    public int PendingDeletes { get; init; }
    /// <summary>Logical bytes the pending entries are predicted to reclaim, from this call's scan.</summary>
    public long PendingBytes { get; init; }
    /// <summary>True when this call met the byte target or exhausted every eligible entry. False when a
    /// per-call limit stopped the sweep; repeating the same call continues.</summary>
    public bool Complete { get; init; } = true;
}
public sealed record BackupFile(string Sha256, long Bytes, string Source, IReadOnlyList<string> RestorePaths);
public sealed record BackupPlan(IReadOnlyList<string> Metadata, IReadOnlyList<BackupFile> Files)
{
    public long UniqueBytes => Files.Sum(f => f.Bytes);
    public IReadOnlyList<string> Rebuildable { get; } = Array.AsReadOnly(new[]
    {
        ".open.lock", "locks/", "workspaces/*.lease", "generations/*.building/", "generations/*/rotation/"
    });
}

public sealed partial class SnapshotStore
{
    internal void PinInternal(GenerationId id) => Write(PathIn("pins", id.Key + ".json"), id);
    public void Pin(GenerationId id)
    {
        using var access = Enter();
        if (File.Exists(ExpiredPath(id))) throw new InvalidOperationException("Cannot pin a reclaimed snapshot.");
        _ = ReadRevision(id);
        PinInternal(id);
    }
    public void Unpin(GenerationId id)
    {
        using var access = Enter();
        File.Delete(PathIn("pins", id.Key + ".json"));
    }
    private sealed record Roots(HashSet<GenerationId> Revisions, HashSet<GenerationId> Owners,
        List<string> Metadata, List<string> Inactive, Dictionary<string,Item> Files,
        List<GenerationId> Expire, List<RevisionInfo> Cut);

    private Roots Trace(GcOptions? options, CancellationToken ct)
    {
        var metadata = new List<string> { Path.Combine(Root, "format") };
        var inactive = new List<string>();
        var roots = new HashSet<GenerationId>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "heads"), "*.json"))
        {
            metadata.Add(file);
            roots.Add(Read<Pointer>(file).Id);
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "pins"), "*.json"))
        {
            metadata.Add(file);
            roots.Add(Read<GenerationId>(file));
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "workspaces"), "*.json"))
        {
            var b = Read<Binding>(file);
            if (!b.Incomplete && options?.KeepClosedWorkspaces == false)
            {
                try
                {
                    // Probe without creating the marker: a missing lease file also means no live writer.
                    using var probe = new FileStream(Path.ChangeExtension(file, ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    inactive.Add(file);
                    continue;
                }
                catch (FileNotFoundException) { inactive.Add(file); continue; }
                catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33) { }
            }
            metadata.Add(file);
            roots.Add(b.Current);
            roots.Add(b.Base);
        }
        // A multi-source BFS gives the shortest logical distance to any protected tip, including both merge parents.
        var graph = new Dictionary<GenerationId, RevisionInfo>();
        var snapshots = new HashSet<GenerationId>();
        var expire = new List<GenerationId>();
        var cut = new List<RevisionInfo>();
        var queue = new Queue<(GenerationId Id, int Distance)>();
        foreach (var root in roots) queue.Enqueue((root, 0));
        var now = DateTime.UtcNow;
        while (queue.TryDequeue(out var visit))
        {
            ct.ThrowIfCancellationRequested();
            var (id, distance) = visit;
            if (graph.ContainsKey(id)) continue;
            var info = Info(ReadRevision(id));
            graph[id] = info;
            metadata.Add(ManifestPath(id));
            if (info.DataReclaimed)
            {
                if (distance == 0) throw new InvalidDataException("Live root has reclaimed data: " + id);
                metadata.Add(ExpiredPath(id));
            }
            else if (options == null || distance < options.KeepLast || now - info.CreatedUtc < options.RetentionWindow ||
                now - info.CreatedUtc < options.MinimumAge) snapshots.Add(id);
            else expire.Add(id);
            if (options?.CurrentOnly == true)
            {
                if (info.LogicalParents.Count > 0 || info.StorageParent != null) cut.Add(info);
                continue;
            }
            foreach (var parent in info.LogicalParents) queue.Enqueue((parent, distance + 1));
        }
        var revisions = graph.Keys.ToHashSet();
        if (options?.CurrentOnly != true)
            foreach (var node in graph.Values)
                for (var p = node.StorageParent; p.HasValue && revisions.Add(p.Value); p = ReadRevision(p.Value).StorageParent)
                    metadata.Add(ManifestPath(p.Value));

        var owners = new HashSet<GenerationId>();
        var files = new Dictionary<string,Item>(ReFS.PathComparer);
        foreach (var id in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            // A retained storage parent protects all inherited bytes. Expand only at a retention boundary.
            bool inherit = graph[id].StorageParent is { } parent && snapshots.Contains(parent);
            IEnumerable<Item> required = inherit ? ReadRevision(id).Updates : Load(id).Items.Values;
            foreach (var item in required)
            {
                if (item.Owner is not { } owner) continue;
                owners.Add(owner);
                string p = Source(item);
                if (!files.TryAdd(p, item)) continue;
                ReFS.NoLinks(p);
                if (new FileInfo(p).Length != item.Entry.Length) throw new InvalidDataException("Invalid generation source: " + p);
            }
        }
        return new(revisions, owners, metadata, inactive, files, expire, cut);
    }

    /// <summary>Back up all still-readable versions and all reachable manifests, including expiration markers.</summary>
    public BackupPlan PlanBackup(CancellationToken ct = default)
    {
        using var guard = Enter(ct, true);
        var plan = LockedBackupPlan(ct);
        foreach (var file in plan.Files)
            if (ReFS.HashFile(file.Source, ct) != file.Sha256) throw new InvalidDataException("Damaged backup source: " + file.Source);
        return plan;
    }

    private long Truncate(RevisionInfo info)
    {
        var r = ReadRevision(info.Id);
        var manifest = ManifestPath(info.Id);
        var cut = CutPath(info.Id);
        var priorBytes = new FileInfo(manifest).Length + (File.Exists(cut) ? new FileInfo(cut).Length : 0);
        var entries = r.StorageParent == null ? r.Updates : Load(info.Id).Items.Values.OrderBy(i => i.Path, StringComparer.Ordinal).ToArray();
        // Notify already-open writers before the atomic replacement. A failed replacement only causes a reload.
        Write(cut, true);
        WriteManifest(manifest, r with { Depth = 0, StorageParent = null, LogicalParents = [],
            HistoryTruncated = true, Updates = entries, Removed = [], Fork = null,
            RootId = r.Fork?.RootId ?? r.RootId, Cursor = r.Fork?.Cursor ?? r.Cursor });
        return new FileInfo(manifest).Length + new FileInfo(cut).Length - priorBytes;
    }

    private sealed record GcCandidate(GenerationId Id, string Path, bool Directory, long Size, DateTime Time, bool Manifest);

    private static void CheckGcOptions(GcOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.BudgetBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.KeepLast, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDeletes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxReclaimedBytes);
        if (options.MinimumAge < TimeSpan.Zero || options.RetentionWindow < TimeSpan.Zero || options.TimeBudget < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
    }

    // One scan classifies and sizes every generation for collection, dry runs and forecasts alike.
    private (long Total, Dictionary<GenerationId, long> Sizes, List<GcCandidate> Candidates) ScanGarbage(
        Roots live, GcOptions options, DateTime now, CancellationToken ct)
    {
        var listing = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        long total = 0;
        var sizes = new Dictionary<GenerationId, long>();
        var candidates = new List<GcCandidate>();
        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(Root, "generations")))
        {
            ct.ThrowIfCancellationRequested();
            ReFS.NoLinks(dir);
            string name = Path.GetFileName(dir);
            bool incomplete = name.EndsWith(".building", StringComparison.Ordinal);
            if (!Guid.TryParseExact(incomplete ? name[..^9] : name, "N", out _)) continue;
            var id = new GenerationId(incomplete ? name[..^9] : name);
            var modified = Directory.GetLastWriteTimeUtc(dir);
            // An interrupted staging directory is never reachable from a manifest and is collected as garbage.
            bool manifest = !incomplete && live.Revisions.Contains(id), owner = !incomplete && live.Owners.Contains(id);
            // An owner can outlive its manifest. Do not partially retire a still-young manifest's data.
            bool protectOwner = !manifest && owner && options.MinimumAge > TimeSpan.Zero &&
                now - File.GetLastWriteTimeUtc(ManifestPath(id)) < options.MinimumAge;
            long size = 0;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", listing))
            {
                ct.ThrowIfCancellationRequested();
                size += file.Length;
                if ((!manifest && !owner) || protectOwner || now - file.LastWriteTimeUtc < options.MinimumAge) continue;
                var relative = Path.GetRelativePath(dir, file.FullName);
                if (relative.StartsWith("files" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    if (live.Files.ContainsKey(file.FullName)) continue;
                }
                else if (relative.StartsWith("rotation" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    if (owner) continue;
                }
                else if (manifest || relative is not ("manifest.bin" or "history.cut" or "data.reclaimed")) continue;
                candidates.Add(new(id, file.FullName, false, file.Length, file.LastWriteTimeUtc, relative == "manifest.bin"));
            }
            total += size;
            sizes[id] = size;
            if (!manifest && !owner && now - modified >= options.MinimumAge)
                candidates.Add(new(id, dir, true, size, modified, false));
        }
        return (total, sizes, candidates);
    }

    // Retired manifests go first so an interruption never leaves a reopenable snapshot behind.
    private static GcCandidate[] SweepOrder(List<GcCandidate> candidates) =>
        candidates.OrderByDescending(d => d.Manifest).ThenBy(d => d.Time).ToArray();

    public GcReport CollectGarbage(GcOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        CheckGcOptions(options);
        using var guard = Enter(ct, true);
        long started = Stopwatch.GetTimestamp();
        var live = Trace(options, ct);
        var (total, _, candidates) = ScanGarbage(live, options, DateTime.UtcNow, ct);
        var ordered = SweepOrder(candidates);
        int retention = live.Inactive.Count + live.Cut.Count + live.Expire.Count;
        // A positive budget has always gated the entire operation, even a destructive history cut.
        if (options.BudgetBytes > 0 && total <= options.BudgetBytes)
            return new(0, 0, total, false) { PendingRetentionSteps = retention,
                PendingDeletes = ordered.Length, PendingBytes = ordered.Sum(c => c.Size) };
        long freed = 0;
        int removed = 0, deleted = 0, expired = 0, truncated = 0, deferred = 0, closed = 0, steps = 0;
        bool Spent() => (options.MaxDeletes > 0 && steps >= options.MaxDeletes) ||
            (options.TimeBudget > TimeSpan.Zero && steps > 0 && Stopwatch.GetElapsedTime(started) >= options.TimeBudget);
        // Retention must finish before any sweep. Each step is atomic and idempotent; a resumed call
        // re-traces the remaining roots instead of trusting the previous candidate list.
        foreach (var path in live.Inactive)
        {
            if (Spent()) break;
            ct.ThrowIfCancellationRequested();
            if (!options.DryRun) File.Delete(path);
            closed++;
            steps++;
        }
        if (!Spent())
            foreach (var info in live.Cut.OrderByDescending(x => x.Depth))
            {
                if (Spent()) break;
                ct.ThrowIfCancellationRequested();
                if (!options.DryRun) total += Truncate(info);
                truncated++;
                steps++;
            }
        foreach (var id in live.Expire)
        {
            if (Spent()) break;
            ct.ThrowIfCancellationRequested();
            if (!options.DryRun)
            {
                Write(ExpiredPath(id), true, false);
                total += new FileInfo(ExpiredPath(id)).Length;
            }
            expired++;
            steps++;
        }
        if (!options.DryRun)
        {
            readView = null;
            lock (spareGate) spare = null;
        }
        int pendingRetention = retention - steps;
        bool metadata = pendingRetention == 0;
        // A budget limit, a per-call limit or cancellation can stop the sweep at any entry. Drop retired owner
        // manifests before individual payloads so no partially reclaimed snapshot can be reopened or pinned.
        int index = 0;
        bool target = false;
        for (; metadata && index < ordered.Length; index++)
        {
            var entry = ordered[index];
            if (options.BudgetBytes > 0 && total - freed <= options.BudgetBytes) { target = true; break; }
            if (options.MaxReclaimedBytes > 0 && freed >= options.MaxReclaimedBytes) break;
            if (Spent()) break;
            ct.ThrowIfCancellationRequested();
            if (options.DryRun)
            {
                if (options.DeferredRetire && entry.Directory) deferred++;
            }
            // A retired directory is queued with the same durable protocol as a destroyed workspace, so a
            // bounded call never waits for recursive deletion and an interruption resumes through the sweep.
            else if (entry.Directory && options.DeferredRetire && Identity(entry.Path) is { } identity &&
                TryRetireDirectory(entry.Path, identity, ct).Queued) deferred++;
            else if (entry.Directory) ReFS.DeleteDirectory(entry.Path, cancellationToken: ct);
            else ReFS.DeleteSingleEntry(entry.Path, false);
            if (entry.Directory || entry.Manifest) removed++;
            freed += entry.Size;
            deleted++;
            steps++;
        }
        long pendingBytes = 0;
        for (int i = index; i < ordered.Length; i++) pendingBytes += ordered[i].Size;
        return new(removed, freed, total - freed, options.BudgetBytes > 0 && total - freed > options.BudgetBytes)
        {
            ExpiredSnapshots = expired, TruncatedSnapshots = truncated, Deleted = deleted, DeferredRetires = deferred,
            ClosedBindingsRemoved = closed, PendingRetentionSteps = pendingRetention,
            PendingDeletes = ordered.Length - index, PendingBytes = pendingBytes,
            Complete = metadata && (target || index == ordered.Length)
        };
    }
}
