namespace FuFuReFS.Store;

public sealed record GcOptions
{
    /// <summary>Zero collects every eligible object. Otherwise stop sweeping at this logical size.</summary>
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
}
public sealed record GcReport(int Removed, long ReclaimedBytes, long RemainingBytes, bool OverBudget)
{
    public int ExpiredSnapshots { get; init; }
    public int TruncatedSnapshots { get; init; }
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
                    using var probe = new FileStream(Path.ChangeExtension(file, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    inactive.Add(file);
                    continue;
                }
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
        var live = Trace(null, ct);
        var data = live.Files.GroupBy(f => f.Value.Entry.Sha256!).Select(g =>
        {
            ct.ThrowIfCancellationRequested();
            var source = g.First();
            if (ReFS.HashFile(source.Key, ct) != g.Key) throw new InvalidDataException("Damaged backup source: " + source.Key);
            return new BackupFile(g.Key, source.Value.Entry.Length, source.Key,
                g.Select(x => Path.GetRelativePath(Root, x.Key)).ToArray());
        }).ToArray();
        return new(live.Metadata, data);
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

    public GcReport CollectGarbage(GcOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegative(options.BudgetBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.KeepLast, 1);
        if (options.MinimumAge < TimeSpan.Zero || options.RetentionWindow < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        using var guard = Enter(ct, true);
        var live = Trace(options, ct);
        var listing = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        long total = 0, freed = 0;
        int count = 0;
        var candidates = new List<(string Path, bool Directory, long Size, DateTime Time, bool Manifest)>();
        var now = DateTime.UtcNow;
        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(Root, "generations")))
        {
            ct.ThrowIfCancellationRequested();
            ReFS.NoLinks(dir);
            string name = Path.GetFileName(dir);
            bool incomplete = name.EndsWith(".building", StringComparison.Ordinal);
            if (!Guid.TryParseExact(incomplete ? name[..^9] : name, "N", out _)) continue;
            var id = new GenerationId(name);
            var modified = Directory.GetLastWriteTimeUtc(dir);
            bool manifest = live.Revisions.Contains(id), owner = live.Owners.Contains(id);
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
                candidates.Add((file.FullName, false, file.Length, file.LastWriteTimeUtc, relative == "manifest.bin"));
            }
            total += size;
            if (!manifest && !owner && now - modified >= options.MinimumAge) candidates.Add((dir, true, size, modified, false));
        }
        if (options.BudgetBytes > 0 && total <= options.BudgetBytes) return new(0, 0, total, false);
        if (!options.DryRun)
        {
            foreach (var path in live.Inactive) File.Delete(path);
            // Compact descendants first. An interruption never strands a live delta behind a shortened chain.
            foreach (var info in live.Cut.OrderByDescending(x => x.Depth)) total += Truncate(info);
            foreach (var id in live.Expire)
            {
                Write(ExpiredPath(id), true, false);
                total += new FileInfo(ExpiredPath(id)).Length;
            }
            readView = null;
            lock (spareGate) spare = null;
        }
        // A budget limit or cancellation can stop the sweep at any entry. Drop retired owner manifests
        // before individual payloads so no partially reclaimed snapshot can be reopened or pinned.
        foreach (var entry in candidates.OrderByDescending(d => d.Manifest).ThenBy(d => d.Time))
        {
            if (options.BudgetBytes > 0 && total - freed <= options.BudgetBytes) break;
            ct.ThrowIfCancellationRequested();
            if (!options.DryRun)
            {
                if (entry.Directory) ReFS.DeleteDirectory(entry.Path, cancellationToken: ct);
                else ReFS.DeleteSingleEntry(entry.Path, false);
            }
            if (entry.Directory || entry.Manifest) count++;
            freed += entry.Size;
        }
        return new(count, freed, total - freed, options.BudgetBytes > 0 && total - freed > options.BudgetBytes)
            { ExpiredSnapshots = live.Expire.Count, TruncatedSnapshots = live.Cut.Count };
    }
}
