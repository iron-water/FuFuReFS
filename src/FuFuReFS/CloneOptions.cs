namespace FuFuReFS;

public enum CloneMode { Auto, RequireBlockClone, PhysicalCopy }

/// <summary>
/// Three-way policy for one source entry of CloneDirectory. Track and SnapshotOnly both materialize the entry so it
/// can be restored; SnapshotOnly additionally marks it in the manifest for callers whose ordinary diff ignores it.
/// Exclude skips the entry before anything is copied or recorded (a directory prunes its whole subtree).
/// </summary>
public enum EntryPolicy
{
    /// <summary>Copy the entry into the destination and record it in the manifest sink.</summary>
    Track,
    /// <summary>Copy the entry like Track, but mark it SnapshotOnly in the manifest; ordinary diffs ignore it.</summary>
    SnapshotOnly,
    /// <summary>Skip the entry completely. Directories are pruned and nothing is recorded.</summary>
    Exclude
}

/// <summary>How SyncDirectory decides that a destination entry can be skipped.</summary>
public enum SyncCompareMode
{
    /// <summary>Skip regular files whose length and last-write time match the source (the historic fast path).</summary>
    Metadata,
    /// <summary>Read both files and compare bytes before skipping, like <see cref="CloneOptions.VerifyContents"/>.</summary>
    Contents,
    /// <summary>
    /// Skip only when the live destination identity still matches <see cref="CloneOptions.KnownDestination"/>;
    /// a changed or missing identity forces a copy instead of trusting destination metadata alone.
    /// </summary>
    FileId
}

// Optional logical roots for copying a subtree or publishing a staged tree under its final name.
public sealed record LinkMapping(string SourceRoot, string DestinationRoot);

public sealed record CloneOptions
{
    public const int DefaultCopyBufferBytes = 1024 * 1024;

    public CloneMode Mode { get; init; } = CloneMode.Auto;
    public int SmallFileBytes { get; init; }
    /// <summary>Collect wall time and accumulated worker time by phase.</summary>
    public bool CollectTimings { get; init; }
    /// <summary>Compare equal-length files byte for byte before skipping them during synchronization.</summary>
    public bool VerifyContents { get; init; }
    /// <summary>Opt in to a verified mirror with journal acceleration. Reuse this instance across syncs.</summary>
    public SyncTracker? Tracker { get; init; }
    /// <summary>Patterns relative to the input directory of CloneDirectory. An empty list selects everything.</summary>
    public IReadOnlyList<string> Include { get; init; } = [];
    /// <summary>Excluded subtrees are never opened. Exclusion takes precedence over inclusion.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
    internal bool Filtered => Include.Count != 0 || Exclude.Count != 0;
    /// <summary>
    /// Per-entry policy for CloneDirectory. Called with the source-relative path (platform separators); null tracks
    /// everything. Exclude prunes the entry and its subtree; SnapshotOnly materializes the entry like Track but marks
    /// it in <see cref="ManifestSink"/>, and <see cref="TreeManifest.Compare"/> ignores marked paths.
    /// </summary>
    public Func<string, EntryPolicy>? Policy { get; init; }
    /// <summary>
    /// Receives every tracked and snapshot-only source entry while CloneDirectory enumerates, avoiding a second
    /// namespace walk. Not valid for CloneFile or SyncDirectory. Discard the sink when the clone fails.
    /// </summary>
    public IManifestSink? ManifestSink { get; init; }
    /// <summary>Destination comparison mode for SyncDirectory (default <see cref="SyncCompareMode.Metadata"/>).</summary>
    public SyncCompareMode SyncCompare { get; init; } = SyncCompareMode.Metadata;
    /// <summary>
    /// A previously captured manifest of the current destination tree for <see cref="SyncCompareMode.FileId"/>.
    /// Entries absent from it, or whose identity/metadata no longer match, are copied from the source.
    /// </summary>
    public TreeManifest? KnownDestination { get; init; }
    internal bool CompareContents => VerifyContents || SyncCompare == SyncCompareMode.Contents;
    internal bool CompareFileId => SyncCompare == SyncCompareMode.FileId;
    public int MaxParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 8);
    public LinkMapping? Links { get; init; }
    /// <summary>Preserve source file last-write timestamps (default true). Set false for ephemeral copies where mtime is unused.</summary>
    public bool PreserveTimestamps { get; init; } = true;
    /// <summary>Upper bound for per-worker physical copy buffer size in bytes (default 1 MiB).</summary>
    public int CopyBufferBytes { get; init; } = DefaultCopyBufferBytes;
    /// <summary>
    /// Use <c>FSCTL_DUPLICATE_EXTENTS_TO_FILE_EX</c> with <c>DUPLICATE_EXTENTS_DATA_EX_SOURCE_ATOMIC</c> on Windows
    /// (falling back to the standard IOCTL if unsupported). Default false to avoid extra range-lock overhead on small files.
    /// </summary>
    public bool AtomicSourceClone { get; init; }
    /// <summary>
    /// Flush cached source pages through a read-only view before Windows block cloning to mitigate legacy ReFS
    /// silent-zero hazards when concurrently cloning freshly written dirty sources (CopyOnWrite#12). Default false.
    /// </summary>
    public bool FlushSourceBeforeClone { get; init; }
}

public readonly record struct CloneReport(long Files, long Directories, long Links, long ClonedBytes,
    long CopiedBytes, long ReferenceLimitFallbacks)
{
    public long Rotations { get; init; }
    public long RotationBytes { get; init; }
    /// <summary>Source entries recorded through <see cref="CloneOptions.ManifestSink"/> with policy SnapshotOnly.</summary>
    public long SnapshotEntries { get; init; }
    public bool UsedBlockCloning => ClonedBytes > 0;
    public OperationTimings? Timings { get; init; }
}

public readonly record struct SyncReport(long Files, long Directories, long Links, long ClonedBytes,
    long CopiedBytes, long ReferenceLimitFallbacks, long UnchangedFiles, long UnchangedLinks,
    long DeletedFiles, long DeletedDirectories)
{
    public TrackingReport? Tracking { get; init; }
    public long DirectoriesScanned { get; init; }
    public bool UsedBlockCloning => ClonedBytes > 0;
    public OperationTimings? Timings { get; init; }
}

public sealed record VolumeCapabilities(string? FileSystem, string? VolumeId, uint ClusterBytes,
    bool SupportsBlockCloning, bool? IsDevDrive, string? UnavailableReason);
