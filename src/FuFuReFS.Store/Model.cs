using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

public readonly record struct GenerationId(string Value)
{
    internal static GenerationId New() => new(Guid.NewGuid().ToString("N"));
    internal string Key => Guid.TryParseExact(Value, "N", out var id) && id.ToString("N") == Value
        ? Value : throw new InvalidDataException("Invalid generation identifier.");
    public override string ToString() => Value ?? "";
}

public sealed record StoreOptions
{
    /// <summary>Admission limits for explicit deferred destruction. Zero disables queuing.</summary>
    public int MaxPendingReclaims { get; init; } = 16;
    /// <summary>Maximum queued logical bytes, including modified and untracked regular files.</summary>
    public long MaxPendingReclaimBytes { get; init; } = 8L << 30;
    /// <summary>MaxParallelism bounds content hashing and copy workers per operation. Path policies run serially within a scan.</summary>
    public CloneOptions CloneOptions { get; init; } = new();
    /// <summary>Limit concurrent file-copy tasks across Apply operations on this store. Zero leaves
    /// scheduling to each operation. Does not limit hashing, enumeration or synchronous deletion.</summary>
    public int MaxCopyWorkers { get; init; }
    public Func<string, EntryPolicy>? Policy { get; init; }
    /// <summary>Change this identifier when the path policy changes to force a fresh index.</summary>
    public string PolicyVersion { get; init; } = "1";
    public int CompactEvery { get; init; } = 32;
    public int RotateAfter { get; init; } = 8000;
    public bool UseJournalNames { get; init; }
    /// <summary>Maximum volume records per streaming workspace scan or recycle window. This does not
    /// increase the public materialized USN batch limit or change the volume's journal configuration.</summary>
    public int JournalScanLimit { get; init; } = 8_000_000;
    /// <summary>Collect per-instance phase totals for SnapshotStore.TakeTimings. Off by default.</summary>
    public bool CollectTimings { get; init; }
    /// <summary>Maximum entries in the validated snapshot retained for reads, manifests and full-root forks. Zero disables reuse.</summary>
    public int ReadIndexCacheEntries { get; init; } = 131_072;
    /// <summary>Opt in to deduplicating new payloads smaller than 4096 bytes. Bounds SHA-256 owner
    /// hints per store instance and per capture. Zero (default) uses the ordinary import pipeline.</summary>
    public int SharedSmallFileEntries { get; init; }
    /// <summary>Extend the bounded owner catalog to all file sizes, including ChangeSet outputs.
    /// When no explicit entry budget is set, use 65,536 entries. May require additional verified reads.</summary>
    public bool ShareWholeFiles { get; init; }
    /// <summary>Consult explicitly built, verified page indexes for Stat and OpenRead.</summary>
    public bool UsePageIndex { get; init; }
    internal int OwnerCapacity => ShareWholeFiles && SharedSmallFileEntries == 0 ? 65_536 : SharedSmallFileEntries;
    /// <summary>Persist a bounded, disposable catalog for the next store instance. Requires a positive
    /// SharedSmallFileEntries. Every selected payload is reopened and verified before sharing.</summary>
    public bool PersistSmallFileHints { get; init; }
    /// <summary>Maximum payload bytes retained per Windows Apply to serve multiple paths from the same
    /// verified small owner. Requires SharedSmallFileEntries; zero disables shared reads, not deduplication.</summary>
    public long SharedSmallFileReadBytes { get; init; } = 4L << 20;
    /// <summary>Optional synchronous read-ahead budget per direct Fork, in bytes. Zero (default) disables it.
    /// Reads whole newly cloned files of at least 8 MiB that fit the remaining budget. Selection among concurrent
    /// copies is unspecified. Only useful for consumers about to read large files; increases open time and I/O.</summary>
    public long ForkReadAheadBytes { get; init; }
    /// <summary>Opt in to trusting identity, size and mtime without journal continuity. Can miss same-metadata edits.</summary>
    public bool TrustMetadataOnRescan { get; init; }
    public int MaxFiles { get; init; } = int.MaxValue;
    public long MaxLogicalBytes { get; init; } = long.MaxValue;
}

public sealed record Checkpoint(GenerationId Id, int ChangedPaths, bool Incremental, int JournalRecords, string? FallbackReason)
{
    /// <summary>New file payloads served by another verified small-file owner in this capture.</summary>
    public int SharedFiles { get; init; }
    public int HashedFiles { get; init; }
    public int ReusedHashes { get; init; }
    public int ScannedDirectories { get; init; }
}
public sealed record WorkspaceChanges(GenerationId From, IReadOnlyList<TreeChange> Changes, bool Incremental,
    int JournalRecords, bool Overflow, string? FallbackReason);
public sealed record PublishResult(bool Published, GenerationId Head, MergePlan? Plan = null)
{
    public string? WorkspaceUpdateError { get; init; }
}
public sealed record RefreshReport(GenerationId Previous, GenerationId Current, int Updated, IReadOnlyList<string> Conflicts);
internal sealed record Item(TreeEntry Entry, GenerationId? Owner, FileAttributes Attributes, EntryPolicy Policy)
{
    // Independent of a physical file ID, path or payload owner. Absent on older v2 manifests.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid LogicalId { get; init; }
    internal Guid Identity => LogicalId != Guid.Empty ? LogicalId : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("legacy-v2\0" + Path)).AsSpan(0, 16));
    internal string Path => Entry.RelativePath;
    // A namespace move can reuse the immutable bytes under their original owner-relative name.
    public string? OwnerPath { get; init; }
    internal string SourcePath => OwnerPath ?? Path;
    internal bool Same(Item? other) => other != null && (Entry with { FileId = null }) == (other.Entry with { FileId = null }) &&
        Policy == other.Policy && ComparableAttributes(Attributes) == ComparableAttributes(other.Attributes);
    private static FileAttributes ComparableAttributes(FileAttributes attributes) => attributes &
        (FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Archive);
}
internal sealed record Revision(GenerationId Id, GenerationId? StorageParent, int Depth, UsnCursor? Cursor, Guid? RootId,
    string PolicyVersion, Item[] Updates, string[] Removed, GenerationId[] LogicalParents, DateTime CreatedUtc,
    bool HistoryTruncated = false)
{
    // Old v2 readers cannot replay an identity overlay. Leave their RootId and Cursor null until compaction.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForkTracking? Fork { get; init; }
    // Optional audit metadata. Older v2 readers ignore a member they do not know and manifests written
    // without it read back as null, so adding it does not change the format or the bytes of older manifests.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommitMetadata? Commit { get; init; }
}
public sealed record RevisionInfo(GenerationId Id, GenerationId? StorageParent, int Depth,
    IReadOnlyList<GenerationId> LogicalParents, DateTime CreatedUtc, bool HistoryTruncated, bool DataReclaimed)
{
    /// <summary>Audit metadata recorded in the generation manifest, or null when it recorded none.</summary>
    public CommitMetadata? Commit { get; init; }
}
internal sealed record Binding(string Root, bool Owned, GenerationId Base, GenerationId Current, Guid? Identity, bool Incomplete = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ForkSeed { get; init; }
    // Keep the v2 binary seed intact. Old bindings rebaseline once; old readers ignore this member.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong ForkJournalBytes { get; init; }
}
internal sealed record Pointer(string Name, GenerationId Id);

public sealed partial class SnapshotStore
{
    public string Root { get; }
    public StoreOptions Options { get; }
    internal string PathIn(string area, string name) => Path.Combine(Root, area, name);
    internal string Generation(GenerationId id) => PathIn("generations", id.Key);
    internal static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Canonical(string input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
    }
    internal string WorkspaceFile(string root, string suffix) => PathIn("workspaces", Key(OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root) + suffix);
    internal static void Write<T>(string path, T value, bool overwrite = true) =>
        AtomicFiles.Write(path, s => JsonSerializer.Serialize(s, value), overwrite);
    internal static T Read<T>(string path)
    {
        ReFS.NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException(path);
    }
    // The v2 marker is a fixed ASCII JSON string. Keep the exact same on-disk bytes and the full
    // JSON parser for legacy, migrating or differently formatted markers. No user text is interpolated.
    private static readonly string Platform = OperatingSystem.IsWindows() ? "Windows" : "Unix";
    private static readonly string CurrentFormat = "FuFuReFS.Store/2/" + Platform;
    private static readonly byte[] FormatBytes = Encoding.UTF8.GetBytes("\"" + CurrentFormat + "\"");

    private static string ReadFormat(string path)
    {
        ReFS.NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length == FormatBytes.Length)
        {
            Span<byte> bytes = stackalloc byte[FormatBytes.Length];
            stream.ReadExactly(bytes);
            if (bytes.SequenceEqual(FormatBytes)) return CurrentFormat;
            stream.Position = 0;
        }
        return JsonSerializer.Deserialize<string>(stream) ?? throw new InvalidDataException(path);
    }

    private SnapshotStore(string root, StoreOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CompactEvery, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RotateAfter, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.JournalScanLimit, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxFiles);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxCopyWorkers);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxPendingReclaims);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxPendingReclaimBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.ReadIndexCacheEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SharedSmallFileEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SharedSmallFileReadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.ForkReadAheadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxLogicalBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CloneOptions.MaxParallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CloneOptions.CopyBufferBytes, 4096);
        ArgumentOutOfRangeException.ThrowIfNegative(options.CloneOptions.SmallFileBytes);
        if (!Enum.IsDefined(options.CloneOptions.Mode)) throw new ArgumentOutOfRangeException(nameof(options));
        Options = options;
        if (options.MaxCopyWorkers > 0)
            copyScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, options.MaxCopyWorkers, 1).ConcurrentScheduler;
        timings = options.CollectTimings ? [] : null;
        Root = ReFS.PrivateDirectory(Canonical(root));
        string marker = Path.Combine(Root, "format");
        using var init = AtomicFiles.Lock(Path.Combine(Root, ".open.lock"), default);
        string format = CurrentFormat;
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(Root).Any(p => Path.GetFileName(p) != ".open.lock"))
                throw new IOException("SnapshotStore requires a private empty directory.");
            AtomicFiles.Write(marker, static file => file.Write(FormatBytes), false);
        }
        string found = ReadFormat(marker);
        if (found != format && found != "FuFuReFS.Store/1/" + Platform && found != format + "/migrating")
            throw new InvalidDataException("Incompatible snapshot store format.");
        foreach (string area in new[] {"generations", "heads", "workspaces", "pins", "locks"})
            ReFS.PrivateDirectory(Path.Combine(Root, area));
        if (!File.Exists(PathIn("locks", "gc"))) AtomicFiles.Write(PathIn("locks", "gc"), static file => file.Write("1"u8), false);
        if (found != format) Upgrade(marker, format);
        ResumeReclaims();
    }
    public static SnapshotStore Open(string root, StoreOptions? options = null) => new(root, options ?? new());

    // Checkpoints can overlap. Collection, backup planning and format upgrades require exclusive access.
    internal FileStream Enter(CancellationToken ct = default, bool exclusive = false)
    {
        string gate = PathIn("locks", "gc");
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(gate, FileMode.Open, FileAccess.Read, exclusive ? FileShare.None : FileShare.Read); }
            catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33 && Environment.TickCount64 < deadline)
            { ct.WaitHandle.WaitOne(25); }
        }
    }
    internal string CheckRoot(string directory)
    {
        string root = Canonical(directory);
        if (ReFS.Within(root, Root) || ReFS.Within(Root, root)) throw new IOException("The store and workspace must be disjoint.");
        return root;
    }
    private static string BranchKey(string branch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        return Key(branch);
    }
    private string HeadPath(string branch) => PathIn("heads", BranchKey(branch) + ".json");
    private FileStream LockBranch(string branch, CancellationToken ct) => AtomicFiles.Lock(PathIn("locks", BranchKey(branch) + ".lock"), ct);
    public GenerationId Head(string branch)
    {
        var h = Read<Pointer>(HeadPath(branch));
        if (h.Name != branch) throw new InvalidDataException("Branch name mismatch.");
        _ = h.Id.Key;
        return h.Id;
    }
    public bool TryHead(string branch, out GenerationId id)
    {
        try { id = Head(branch); return true; }
        catch (FileNotFoundException) { id = default; return false; }
    }
    public void CreateBranch(string branch, GenerationId from)
    {
        using var access = Enter();
        using var guard = LockBranch(branch, default);
        EnsureAvailable(from);
        var chain = Options.ReadIndexCacheEntries == 0 ? null : new List<ManifestStamp>();
        DirectoryIndex index;
        Revision revision;
        // The initial capture and earlier branch creation can leave an unbound, verified index.
        // Recheck every manifest before reusing it, including after a concurrent history cut.
        if (chain != null && TakeSpare(from, forFork: true) is { Proof: { } stamps } cached && Matches(stamps, default))
        {
            index = cached.Index;
            revision = cached.Revision;
            chain.AddRange(stamps);
        }
        else index = LoadIndex(from, requireAvailable: false, out revision, chain);
        var proof = RememberIndex(index, revision, chain, sharedWithWriter: true).Proof;
        Write(HeadPath(branch), new Pointer(branch, from), false);
        // A subsequent fork can verify the chain and take exclusive ownership of this mutable copy.
        lock (spareGate) spare = (revision, index, proof);
    }
    public bool DeleteBranch(string branch, GenerationId expected)
    {
        using var access = Enter();
        using var guard = LockBranch(branch, default);
        if (Head(branch) != expected) return false;
        File.Delete(HeadPath(branch));
        return true;
    }
    public GenerationId Initialize(string branch, string source, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        using var guard = LockBranch(branch, ct);
        if (File.Exists(HeadPath(branch))) throw new IOException("Branch already exists.");
        string root = CheckRoot(source);
        var first = Capture(root, null, null, ct);
        ct.ThrowIfCancellationRequested();
        Write(HeadPath(branch), new Pointer(branch, first.Revision.Id), false);
        RememberInitial(first.Revision, first.ManifestDigest);
        // A first import has a single storage manifest. Its digest authenticates exactly this index.
        ManifestStamp[]? proof = Options.ReadIndexCacheEntries > 0 && first.Index.Items.Count <= Options.ReadIndexCacheEntries
            ? [new(first.Revision.Id, first.ManifestDigest)] : null;
        lock (spareGate) spare = (first.Revision, first.Index, proof);
        return first.Revision.Id;
    }
}
