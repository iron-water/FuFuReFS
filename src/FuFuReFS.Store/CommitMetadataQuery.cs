namespace FuFuReFS.Store;

/// <summary>One generation as an audit row: its revision facts, the metadata recorded in its manifest and,
/// when asked for, its change statistics.</summary>
public sealed record CommitRecord
{
    /// <summary>Revision facts. <see cref="RevisionInfo.Commit"/> holds the metadata.</summary>
    public required RevisionInfo Revision { get; init; }
    /// <summary>Change statistics against the first logical parent, or null when they were not requested.</summary>
    public CommitStatistics? Statistics { get; init; }
    public GenerationId Id => Revision.Id;
    public DateTime CreatedUtc => Revision.CreatedUtc;
    public CommitMetadata? Metadata => Revision.Commit;
}

/// <summary>Bounds, continuation and filters for one audit page.</summary>
public sealed record CommitListOptions
{
    /// <summary>Maximum generations inspected by one call. Must be positive. Default 128.</summary>
    public int MaxGenerations { get; init; } = 128;
    /// <summary>Maximum rows returned in the page. Zero means no row bound. Default 64.</summary>
    public int Limit { get; init; } = 64;
    /// <summary>Continue inspecting at this generation, taken from <see cref="CommitListPage.Resume"/>.</summary>
    public GenerationId? ContinueFrom { get; init; }
    /// <summary>Compute change statistics for every returned row. Each row then replays one manifest chain,
    /// so a page of statistics costs more than a page of metadata. Default false.</summary>
    public bool IncludeStatistics { get; init; }
    /// <summary>Compare <see cref="CommitMetadata.Caller"/> with this value using ordinal equality.</summary>
    public string? Caller { get; init; }
    /// <summary>Compare <see cref="CommitMetadata.Origin"/> with this value using ordinal equality.</summary>
    public string? Origin { get; init; }
    /// <summary>Compare <see cref="CommitMetadata.CorrelationId"/> with this value using ordinal equality.</summary>
    public string? CorrelationId { get; init; }
    /// <summary>Also return generations that recorded no metadata. Default false, because this listing is an
    /// audit trail. Ignored when a filter is set: a generation without metadata cannot satisfy it.</summary>
    public bool IncludeUnannotated { get; init; }
}

/// <summary>One bounded page of audit rows along the first logical parents of a head, newest first. A merged
/// side branch is not flattened into the page.</summary>
public sealed record CommitListPage
{
    public IReadOnlyList<CommitRecord> Commits { get; init; } = [];
    /// <summary>Generation to pass as <see cref="CommitListOptions.ContinueFrom"/> for the next page, or null
    /// when the walk reached its end or a proven boundary.</summary>
    public GenerationId? Resume { get; init; }
    public required HistoryStop Stop { get; init; }
    /// <summary>Generations examined by this call, including those the audit filter dropped.</summary>
    public int Inspected { get; init; }
}

public sealed partial class SnapshotStore
{
    /// <summary>Audit metadata recorded in one generation manifest, or null when it recorded none. The
    /// metadata is revalidated on read, so a damaged or foreign manifest fails closed.</summary>
    /// <exception cref="IOException">The manifest or the generation directory is absent (a
    /// <see cref="FileNotFoundException"/> or a <see cref="DirectoryNotFoundException"/>).</exception>
    public CommitMetadata? GetCommitMetadata(GenerationId id)
    {
        _ = id.Key;
        using var access = Enter();
        return ReadRevision(id).Commit;
    }

    /// <summary>Change statistics of one generation against its first logical parent. Reads manifests only,
    /// so a generation whose payloads were reclaimed still counts. A missing manifest in either chain is
    /// reported as <see cref="CommitStatistics.Complete"/> false with zero counts, never as a partial guess.</summary>
    public CommitStatistics GetCommitStatistics(GenerationId id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = id.Key;
        using var access = Enter(ct);
        return StatisticsOf(ReadRevision(id), ct);
    }

    /// <summary>One generation with its metadata and, on request, its change statistics.</summary>
    public CommitRecord GetCommit(GenerationId id, bool statistics = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = id.Key;
        using var access = Enter(ct);
        var revision = ReadRevision(id);
        return new() { Revision = Info(revision), Statistics = statistics ? StatisticsOf(revision, ct) : null };
    }

    /// <summary>Audit trail of a branch: its annotated generations along first logical parents, newest first.
    /// The shared store lock is held for the whole query, so collection cannot retire manifests meanwhile.</summary>
    public CommitListPage ListCommits(string branch, CommitListOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var access = Enter(ct);
        return ListCommitsCore(Head(branch), options ?? new(), ct);
    }

    /// <summary>Audit trail along the first logical parents of one generation, newest first.</summary>
    public CommitListPage ListCommits(GenerationId head, CommitListOptions? options = null, CancellationToken ct = default)
    {
        _ = head.Key;
        using var access = Enter(ct);
        return ListCommitsCore(head, options ?? new(), ct);
    }

    private CommitListPage ListCommitsCore(GenerationId head, CommitListOptions options, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Limit);
        if (options.ContinueFrom is { } continued) _ = continued.Key;
        foreach (var filter in new[] { options.Caller, options.Origin, options.CorrelationId })
            if (filter != null && string.IsNullOrWhiteSpace(filter))
                throw new ArgumentException("A commit audit filter must not be blank.", nameof(options));
        var rows = new List<CommitRecord>();
        GenerationId? next = options.ContinueFrom ?? head;
        int inspected = 0;
        var stop = HistoryStop.Limit;
        GenerationId? resume = null;
        while (next is { } current)
        {
            ct.ThrowIfCancellationRequested();
            if (inspected >= options.MaxGenerations)
            {
                stop = HistoryStop.Limit;
                resume = current;
                break;
            }
            Revision revision;
            try { revision = ReadRevision(current); }
            catch (FileNotFoundException) { stop = HistoryStop.MissingManifest; break; }
            catch (DirectoryNotFoundException) { stop = HistoryStop.MissingManifest; break; }
            inspected++;
            if (Matches(revision.Commit, options))
            {
                if (options.Limit > 0 && rows.Count >= options.Limit)
                {
                    stop = HistoryStop.Limit;
                    resume = current;
                    break;
                }
                rows.Add(new CommitRecord
                {
                    Revision = Info(revision),
                    Statistics = options.IncludeStatistics ? StatisticsOf(revision, ct) : null
                });
            }
            if (revision.HistoryTruncated)
            {
                stop = HistoryStop.Truncated;
                resume = null;
                break;
            }
            if (revision.LogicalParents.Length == 0)
            {
                stop = HistoryStop.Root;
                resume = null;
                break;
            }
            next = revision.LogicalParents[0];
        }
        return new CommitListPage { Commits = rows.AsReadOnly(), Resume = resume, Stop = stop, Inspected = inspected };
    }

    private static bool Matches(CommitMetadata? metadata, CommitListOptions options)
    {
        if (options.Caller != null || options.Origin != null || options.CorrelationId != null)
        {
            if (metadata is null) return false;
            return (options.Caller is null || string.Equals(metadata.Caller, options.Caller, StringComparison.Ordinal)) &&
                (options.Origin is null || string.Equals(metadata.Origin, options.Origin, StringComparison.Ordinal)) &&
                (options.CorrelationId is null || string.Equals(metadata.CorrelationId, options.CorrelationId, StringComparison.Ordinal));
        }
        return metadata != null || options.IncludeUnannotated;
    }

    // Statistics are derived from the manifests rather than stored with the commit, so they cannot disagree
    // with the tree they describe and stay available after payload reclamation. Readable manifests only:
    // a missing chain reports itself instead of being counted as an empty difference.
    private CommitStatistics StatisticsOf(Revision revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var basis = revision.LogicalParents.Length == 0 ? (GenerationId?)null : revision.LogicalParents[0];
        var after = TryStatisticsTree(revision.Id, ct);
        var before = basis is { } parent ? TryStatisticsTree(parent, ct) : new TreeManifest([], true);
        if (after is null || before is null)
            return new() { Generation = revision.Id, Basis = basis, Complete = false };
        int added = 0, modified = 0, deleted = 0, filesAdded = 0, filesModified = 0, filesDeleted = 0;
        long bytesAdded = 0, bytesRemoved = 0;
        // Snapshot-only entries belong to the tree, so the statistics include them like the manifest does.
        foreach (var change in before.Compare(after, includeSnapshotOnly: true))
        {
            ct.ThrowIfCancellationRequested();
            bool wasFile = change.Before?.Kind == EntryKind.File;
            bool isFile = change.After?.Kind == EntryKind.File;
            if (change.Before is null)
            {
                added++;
                if (isFile) { filesAdded++; bytesAdded += change.After!.Length; }
            }
            else if (change.After is null)
            {
                deleted++;
                if (wasFile) { filesDeleted++; bytesRemoved += change.Before.Length; }
            }
            else
            {
                modified++;
                if (wasFile || isFile) filesModified++;
                if (wasFile) bytesRemoved += change.Before.Length;
                if (isFile) bytesAdded += change.After.Length;
            }
        }
        return new()
        {
            Generation = revision.Id,
            Basis = basis,
            Complete = true,
            Added = added,
            Modified = modified,
            Deleted = deleted,
            FilesAdded = filesAdded,
            FilesModified = filesModified,
            FilesDeleted = filesDeleted,
            BytesAdded = bytesAdded,
            BytesRemoved = bytesRemoved
        };
    }

    // Load replays the stored chain through verified manifests. A missing manifest anywhere in that chain
    // surfaces as absence; a damaged one keeps throwing, because corruption is never reported as "no data".
    private TreeManifest? TryStatisticsTree(GenerationId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try { return Load(id).Tree(); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
