namespace FuFuReFS.Store;

public sealed record GcOptions
{
    /// <summary>Logical bytes under generations. Zero reclaims every unreachable generation.</summary>
    public long BudgetBytes { get; init; }
    /// <summary>Keep resumable workspaces by default. An explicit opt-out never drops an open lease.</summary>
    public bool KeepClosedWorkspaces { get; init; } = true;
    public TimeSpan MinimumAge { get; init; }
    public bool DryRun { get; init; }
}
public sealed record GcReport(int Removed, long ReclaimedBytes, long RemainingBytes, bool OverBudget);
public sealed record BackupFile(string Sha256, long Bytes, string Source, IReadOnlyList<string> RestorePaths);
public sealed record BackupPlan(IReadOnlyList<string> Metadata, IReadOnlyList<BackupFile> Files)
{
    public long UniqueBytes => Files.Sum(f => f.Bytes);
    /// <summary>Store-relative transient paths and glob patterns that can be omitted during backup.</summary>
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
        _ = ReadRevision(id);
        PinInternal(id);
    }
    public void Unpin(GenerationId id)
    {
        using var access = Enter();
        File.Delete(PathIn("pins", id.Key + ".json"));
    }
    private sealed record Roots(HashSet<GenerationId> Revisions, HashSet<GenerationId> Data,
        List<string> Metadata, List<string> Inactive, Dictionary<string,Item> Files);

    private Roots Trace(bool keepClosed, CancellationToken ct)
    {
        var metadata = new List<string> { Path.Combine(Root, "format") };
        var inactive = new List<string>();
        var pending = new Stack<GenerationId>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "heads"), "*.json"))
        {
            metadata.Add(file);
            pending.Push(Read<Pointer>(file).Id);
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "pins"), "*.json"))
        {
            metadata.Add(file);
            pending.Push(Read<GenerationId>(file));
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "workspaces"), "*.json"))
        {
            if (!keepClosed)
            {
                try
                {
                    using var probe = new FileStream(Path.ChangeExtension(file, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    inactive.Add(file);
                    continue;
                }
                catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33) { }
            }
            var b = Read<Binding>(file);
            metadata.Add(file);
            pending.Push(b.Current);
            pending.Push(b.Base);
        }
        var revisions = new HashSet<GenerationId>();
        var owners = new HashSet<GenerationId>();
        var files = new Dictionary<string,Item>(ReFS.PathComparer);
        while (pending.TryPop(out var id))
        {
            ct.ThrowIfCancellationRequested();
            if (!revisions.Add(id)) continue;
            var r = ReadRevision(id);
            metadata.Add(Path.Combine(Generation(id), "manifest.bin"));
            if (r.Parent.HasValue) pending.Push(r.Parent.Value);
            foreach (var item in r.Updates)
            {
                if (item.Owner is not { } owner) continue;
                owners.Add(owner);
                string p = Source(item);
                if (!files.TryAdd(p, item)) continue;
                ReFS.NoLinks(p);
                if (new FileInfo(p).Length != item.Entry.Length) throw new InvalidDataException("Invalid generation source: " + p);
            }
        }
        return new(revisions, owners, metadata, inactive, files);
    }
    /// <summary>Paths are local to this store. Keep writers and collection paused while copying a plan.</summary>
    public BackupPlan PlanBackup(CancellationToken ct = default)
    {
        using var guard = Enter(ct, true);
        var live = Trace(true, ct);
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
    public GcReport CollectGarbage(GcOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegative(options.BudgetBytes);
        if (options.MinimumAge < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        using var guard = Enter(ct, true);
        var live = Trace(options.KeepClosedWorkspaces, ct);
        long total = 0, freed = 0;
        int count = 0;
        var candidates = new List<(string Directory, long Size, DateTime Modified)>();
        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(Root, "generations")))
        {
            ct.ThrowIfCancellationRequested();
            ReFS.NoLinks(dir);
            string name = Path.GetFileName(dir);
            bool incomplete = name.EndsWith(".building", StringComparison.Ordinal);
            if (!Guid.TryParseExact(incomplete ? name[..^9] : name, "N", out _)) continue;
            var id = new GenerationId(name);
            long size = new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
            }).Sum(f => f.Length);
            total += size;
            if (live.Revisions.Contains(id) || live.Data.Contains(id)) continue;
            var time = Directory.GetLastWriteTimeUtc(dir);
            if (time <= DateTime.UtcNow - options.MinimumAge) candidates.Add((dir, size, time));
        }
        if (!options.DryRun) foreach (var path in live.Inactive) File.Delete(path);
        foreach (var entry in candidates.OrderBy(d => d.Modified))
        {
            if (options.BudgetBytes > 0 && total - freed <= options.BudgetBytes) break;
            ct.ThrowIfCancellationRequested();
            if (!options.DryRun) ReFS.DeleteDirectory(entry.Directory, cancellationToken: ct);
            count++;
            freed += entry.Size;
        }
        return new(count, freed, total - freed, options.BudgetBytes > 0 && total - freed > options.BudgetBytes);
    }
}
