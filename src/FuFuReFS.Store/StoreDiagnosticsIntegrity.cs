namespace FuFuReFS.Store;

/// <summary>Options for SnapshotStore.CheckIntegrity. The check is read-only and may read every live payload.</summary>
public sealed record IntegrityOptions
{
    /// <summary>Recompute SHA-256 for each referenced payload. False verifies presence and recorded length only.</summary>
    public bool HashPayloads { get; init; } = true;
    /// <summary>Include manifests that no branch head, pin or workspace reaches. Such generations are usually
    /// unpublished candidates waiting for collection.</summary>
    public bool IncludeUnreachable { get; init; } = true;
}

/// <summary>Integrity of one generation manifest, storage chain and snapshot. Counts come from verified
/// manifests; byte counts are recorded logical entry sizes, not physical allocation.</summary>
public sealed record GenerationIntegrity(
    GenerationId Id,
    RevisionInfo? Revision,
    bool Reachable,
    bool ManifestVerified,
    bool DataReclaimed,
    long Entries,
    long Files,
    long Directories,
    long Links,
    long SnapshotOnlyFiles,
    long LogicalBytes,
    long PayloadSourcesChecked,
    long PayloadSourcesVerified,
    long PayloadBytesVerified,
    IReadOnlyList<StoreDiagnosticIssue> Issues)
{
    public bool Healthy => ManifestVerified && Issues.Count == 0;
}

/// <summary>Store-wide integrity result. SourcesHashed and BytesHashed count distinct payloads actually read
/// and hashed once; they are logical bytes verified, not physical usage.</summary>
public sealed record StoreIntegrity(
    IReadOnlyList<GenerationIntegrity> Generations,
    IReadOnlyList<StoreDiagnosticIssue> Issues,
    long SourcesHashed,
    long BytesHashed)
{
    public bool Healthy => Issues.Count == 0 && Generations.All(g => g.Healthy);
}

/// <summary>Recorded logical and content-deduplicated payload accounting. UniquePayloads counts distinct
/// SHA-256 digests and StoredSources distinct owner-relative stored copies; every byte field is a sum of
/// manifest-recorded lengths, not physical allocation or reserved space.</summary>
public sealed record PayloadStatistics(
    int Generations,
    long Files,
    long Directories,
    long Links,
    long SnapshotOnlyFiles,
    long LogicalBytes,
    long UniquePayloads,
    long UniquePayloadBytes,
    long StoredSources,
    long StoredSourceBytes,
    int ReclaimedExcluded)
{
    /// <summary>Logical bytes attributed to entries whose SHA-256 was already counted in the same scope.</summary>
    public long DuplicateLogicalBytes => LogicalBytes - UniquePayloadBytes;
}

public sealed partial class SnapshotStore
{
    private sealed record PayloadCheck(bool Exists, long Length, string? Sha256, bool ReadOnly, string? Error);

    private sealed class PayloadAudit
    {
        private readonly Dictionary<string, PayloadCheck> cache = new(ReFS.PathComparer);
        internal long HashedSources { get; private set; }
        internal long HashedBytes { get; private set; }

        internal PayloadCheck Inspect(string source, bool hash, CancellationToken ct)
        {
            if (cache.TryGetValue(source, out var known)) return known;
            PayloadCheck check;
            try
            {
                ReFS.NoLinks(source);
                var attributes = File.GetAttributes(source);
                if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException("Stored payload is not a plain file: " + source);
                bool readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
                if (hash)
                {
                    string digest = ReFS.HashFile(source, ct, out long bytes);
                    check = new(true, bytes, digest, readOnly, null);
                }
                else
                {
                    var info = new FileInfo(source);
                    check = info.Exists ? new(true, info.Length, null, readOnly, null) : new(false, 0, null, false, null);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (IsDiagnosticError(e)) { check = new(false, 0, null, false, e.Message); }
            cache.Add(source, check);
            if (hash && check is { Exists: true, Sha256: not null })
            {
                HashedSources++;
                HashedBytes = checked(HashedBytes + check.Length);
            }
            return check;
        }
    }

    /// <summary>Verifies manifests, storage and logical chains and every payload referenced by the inspected
    /// snapshots without following links or writing state. A payload only verifies when it is a plain read-only
    /// file whose length and recomputed SHA-256 match the manifest; a writable payload is reported and still
    /// hashed. Holds the shared store lock while hashing, so exclusive collection and backup planning wait.
    /// Expired generations are verified from metadata only.</summary>
    public StoreIntegrity CheckIntegrity(IntegrityOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        using var access = Enter(ct);
        var graph = CollectRootGraph(ct);
        var issues = new List<StoreDiagnosticIssue>(graph.Issues);
        var scan = ScanGenerationDirectories(issues, ct);
        var audit = new PayloadAudit();
        var generations = new List<GenerationIntegrity>();
        foreach (var id in scan.Manifests)
        {
            ct.ThrowIfCancellationRequested();
            bool reachable = graph.Reachable.ContainsKey(id);
            if (!reachable && !options.IncludeUnreachable) continue;
            generations.Add(InspectGeneration(id, reachable, options.HashPayloads, audit, ct));
        }
        return new(generations, issues, audit.HashedSources, audit.HashedBytes);
    }

    /// <summary>Logical and content-deduplicated payload accounting. Without a generation it covers every
    /// reachable generation whose payloads were not reclaimed and counts the excluded ones; a specific
    /// generation reports its visible tree and requires available data. It fails closed instead of returning
    /// partial totals when a root, pointer, binding or reachable manifest cannot be read. Values are recorded
    /// lengths, not physical usage.</summary>
    public PayloadStatistics MeasurePayloads(GenerationId? generation = null, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        var ids = new List<GenerationId>();
        int excluded = 0;
        if (generation is { } single)
        {
            EnsureAvailable(single);
            ids.Add(single);
        }
        else
        {
            var graph = CollectRootGraph(ct);
            var missing = graph.Issues.Where(issue => issue.Code is "generation" or "root" or "pin" or "workspace" or
                "branch-pointer" or "chain" or "cycle").ToArray();
            if (missing.Length != 0)
                throw new InvalidDataException("Payload statistics require every root and reachable manifest: " +
                    string.Join("; ", missing.Select(issue => issue.Code + " " + issue.Subject)));
            foreach (var id in graph.Reachable.Keys.OrderBy(id => id.Value, StringComparer.Ordinal))
            {
                if (graph.Reachable[id].DataReclaimed)
                {
                    excluded++;
                    continue;
                }
                ids.Add(id);
            }
        }
        var digests = new Dictionary<string, long>(StringComparer.Ordinal);
        var sources = new Dictionary<string, long>(ReFS.PathComparer);
        long files = 0, directories = 0, links = 0, snapshotOnly = 0, logical = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var index = Load(id);
            var tree = index.Tree();
            files = checked(files + tree.FileCount);
            directories = checked(directories + tree.DirectoryCount);
            links = checked(links + tree.LinkCount);
            logical = checked(logical + tree.LogicalBytes);
            foreach (var entry in tree.Entries)
            {
                if (entry.Kind != EntryKind.File) continue;
                if (entry.SnapshotOnly) snapshotOnly++;
                _ = digests.TryAdd(entry.Sha256!, entry.Length);
            }
            foreach (var item in index.Items.Values)
            {
                if (item.Entry.Kind != EntryKind.File) continue;
                _ = sources.TryAdd(Source(item), item.Entry.Length);
            }
        }
        long uniqueBytes = 0;
        foreach (long length in digests.Values) uniqueBytes = checked(uniqueBytes + length);
        long storedBytes = 0;
        foreach (long length in sources.Values) storedBytes = checked(storedBytes + length);
        return new(ids.Count, files, directories, links, snapshotOnly, logical, digests.Count, uniqueBytes,
            sources.Count, storedBytes, excluded);
    }

    private GenerationIntegrity InspectGeneration(GenerationId id, bool reachable, bool hashPayloads, PayloadAudit audit,
        CancellationToken ct)
    {
        var problems = new List<StoreDiagnosticIssue>();
        RevisionInfo? revision = null;
        bool verified = false;
        try
        {
            revision = Info(ReadRevision(id));
            verified = true;
        }
        catch (Exception e) when (IsDiagnosticError(e)) { problems.Add(new("manifest", id.Value, e.Message)); }
        bool reclaimed = revision?.DataReclaimed ?? false;
        if (!verified)
            return new(id, null, reachable, false, reclaimed, 0, 0, 0, 0, 0, 0, 0, 0, 0, problems);
        DirectoryIndex index;
        try { index = Load(id); }
        catch (Exception e) when (IsDiagnosticError(e))
        {
            problems.Add(new("chain", id.Value, e.Message));
            return new(id, revision, reachable, true, reclaimed, 0, 0, 0, 0, 0, 0, 0, 0, 0, problems);
        }
        var tree = index.Tree();
        long snapshotOnly = 0;
        foreach (var entry in tree.Entries)
            if (entry.Kind == EntryKind.File && entry.SnapshotOnly) snapshotOnly++;
        long checkedSources = 0, verifiedSources = 0, verifiedBytes = 0;
        if (!reclaimed)
        {
            var expected = new Dictionary<string, (string Path, long Length, string Sha256)>(ReFS.PathComparer);
            foreach (var item in index.Items.Values)
            {
                if (item.Entry.Kind != EntryKind.File) continue;
                string source = Source(item);
                string digest = item.Entry.Sha256 ?? "";
                if (expected.TryGetValue(source, out var prior))
                {
                    if (prior.Length != item.Entry.Length || !string.Equals(prior.Sha256, digest, StringComparison.Ordinal))
                        problems.Add(new("payload-metadata", item.Path,
                            "Entries disagree about the recorded length or hash of stored payload " + source));
                    continue;
                }
                expected.Add(source, (item.Path, item.Entry.Length, digest));
            }
            foreach (var (source, expect) in expected.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var check = audit.Inspect(source, hashPayloads, ct);
                checkedSources++;
                if (!check.Exists)
                {
                    problems.Add(new("payload-missing", expect.Path,
                        source + (check.Error is { } error ? ": " + error : ": file not found")));
                    continue;
                }
                bool length = check.Length == expect.Length;
                if (!length)
                    problems.Add(new("payload-length", expect.Path,
                        $"{source}: manifest records {expect.Length} bytes, stored file has {check.Length}"));
                if (!check.ReadOnly)
                    problems.Add(new("payload-writable", expect.Path, source + ": stored payload is not read-only"));
                bool hash = !hashPayloads || string.Equals(check.Sha256, expect.Sha256, StringComparison.Ordinal);
                if (hashPayloads && !hash)
                    problems.Add(new("payload-hash", expect.Path,
                        $"{source}: manifest records {expect.Sha256}, stored SHA-256 is {check.Sha256}"));
                if (length && hash && check.ReadOnly)
                {
                    verifiedSources++;
                    verifiedBytes = checked(verifiedBytes + check.Length);
                }
            }
        }
        return new(id, revision, reachable, true, reclaimed, tree.Entries.Count, tree.FileCount, tree.DirectoryCount,
            tree.LinkCount, snapshotOnly, tree.LogicalBytes, checkedSources, verifiedSources, verifiedBytes, problems);
    }
}
