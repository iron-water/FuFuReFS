using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuReFS.Store;

/// <summary>One restored file in a local backup snapshot: its store-relative path, content receipt and file metadata.</summary>
public sealed record LocalBackupEntry(string Path, ChunkReceipt Receipt, long LastWriteUtcTicks, FileAttributes Attributes);

/// <summary>
/// Immutable local backup snapshot. Every backed-up store metadata file and payload is kept deduplicated
/// in the content-addressed chunk store under the backup root; entries reference receipts, never raw bytes.
/// </summary>
public sealed record LocalBackupSnapshot(
    int Version,
    string Id,
    DateTime CreatedUtc,
    string StoreRoot,
    LocalBackupEntry[] Metadata,
    LocalBackupEntry[] Files)
{
    /// <summary>SHA-256 over the semantic manifest content; detects corruption that still parses as JSON.</summary>
    public string Digest { get; init; } = "";
}

public sealed record LocalBackupReport(string SnapshotId, DateTime CreatedUtc, int MetadataCount, int FileCount,
    long PayloadBytes, long NewBytes)
{
    /// <summary>True when the caller explicitly enabled verified object reuse for this export.</summary>
    public bool Incremental { get; init; }
    /// <summary>Unique payload objects reused from earlier snapshots without opening or chunking their source.</summary>
    public int ReusedObjects { get; init; }
    /// <summary>Payload bytes of <see cref="ReusedObjects"/>; the stored objects were still verified through the chunk store.</summary>
    public long ReusedBytes { get; init; }
    /// <summary>Unique payload objects read from the store and chunked into the backup object store.</summary>
    public int ReadObjects { get; init; }
    /// <summary>Payload bytes of <see cref="ReadObjects"/>.</summary>
    public long ReadBytes { get; init; }
    /// <summary>Stored objects rejected by verification before the export fell back to a source read.</summary>
    public int RejectedObjects { get; init; }
}

public sealed record LocalBackupVerification(string SnapshotId, int Objects, long Bytes);

public sealed record LocalBackupRestoreReport(string SnapshotId, string Destination, int MetadataCount, int FileCount,
    long Bytes);

public sealed record LocalBackupCollection(int KeptSnapshots, int RemovedSnapshots, int KeptObjects);

public sealed partial class SnapshotStore
{
    /// <summary>Write an immutable, content-deduplicated local backup snapshot of this store under <paramref name="backupRoot"/>.</summary>
    public LocalBackupReport BackupTo(string backupRoot, CancellationToken ct = default) =>
        LocalBackup.Backup(this, backupRoot, LocalBackupOptions.Strict, ct);

    /// <summary>Write a local backup snapshot with explicit options. Only <see cref="LocalBackupOptions.ReuseVerifiedObjects"/>
    /// opts in to reusing payload objects stored by earlier snapshots instead of re-reading their source.</summary>
    public LocalBackupReport BackupTo(string backupRoot, LocalBackupOptions options, CancellationToken ct = default) =>
        LocalBackup.Backup(this, backupRoot, options, ct);

    // Same selection as PlanBackup, for callers that already hold the exclusive store lease.
    // Payload digests are verified while the bytes pass through ChunkStore.Put.
    internal BackupPlan LockedBackupPlan(CancellationToken ct)
    {
        var live = Trace(null, ct);
        var data = live.Files.GroupBy(f => f.Value.Entry.Sha256!).Select(g =>
        {
            ct.ThrowIfCancellationRequested();
            var source = g.First();
            return new BackupFile(g.Key, source.Value.Entry.Length, source.Key,
                g.Select(x => Path.GetRelativePath(Root, x.Key)).ToArray());
        }).ToArray();
        return new(live.Metadata, data);
    }
}

/// <summary>
/// Local, incremental, deduplicated snapshot backups of a <see cref="SnapshotStore"/>.
/// A backup root has a format marker, an exclusive lock file, immutable snapshot manifests under
/// <c>snapshots/</c> and a <c>ChunkStore</c> under <c>objects/</c>. Snapshots are published by one atomic
/// rename; a crash leaves only reusable objects or stale temporary files, never a partial snapshot, and old
/// snapshots are untouched. Workspace bindings, which contain user directory paths, are audited during export
/// and never restored.
/// </summary>
public static partial class LocalBackup
{
    private const int SnapshotVersion = 1;
    private const string SnapshotArea = "snapshots";
    private const string ObjectsArea = "objects";
    private const string LockName = ".backup.lock";
    private const string FormatName = "format";
    private const string FormatValue = "FuFuReFS.LocalBackup/1";
    private static readonly byte[] FormatBytes = Encoding.UTF8.GetBytes(FormatValue);

    /// <summary>Upper bound for a stored snapshot manifest file.</summary>
    public const long MaxManifestBytes = 512L * 1024 * 1024;

    // Only portable file attributes are exported. Structural flags (reparse points, directories) are rejected.
    private const FileAttributes PreservedAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;

    /// <summary>
    /// Export the store's required metadata, unique payloads, timestamps and attributes into
    /// <paramref name="backupRoot"/>. Existing snapshots and objects are reused and never modified.
    /// The default export is strict and complete: every metadata file and every planned payload is
    /// opened, hashed and chunked from its source.
    /// </summary>
    public static LocalBackupReport Backup(SnapshotStore store, string backupRoot, CancellationToken ct = default) =>
        Backup(store, backupRoot, LocalBackupOptions.Strict, ct);

    /// <summary>
    /// Export the store into <paramref name="backupRoot"/> with explicit options. Mutable metadata is always
    /// read and chunked. When <see cref="LocalBackupOptions.ReuseVerifiedObjects"/> is set, a payload source
    /// under an immutable generation owner is not opened or chunked again if an earlier snapshot in the same
    /// backup root exported the exact restore path with the same digest, length, timestamp and attributes;
    /// the stored recipe, chunks, Merkle root and whole-file SHA-256 are verified through the chunk store
    /// before that receipt is reused, and an object that fails verification falls back to reading the source.
    /// Trust boundary: reuse trusts that generation owner payload files are immutable while the exclusive
    /// store lease is held; direct tampering with a source file that also preserves its size, timestamp and
    /// attributes is detected only by the strict default export. See <see cref="LocalBackupOptions"/>.
    /// </summary>
    public static LocalBackupReport Backup(SnapshotStore store, string backupRoot, LocalBackupOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        string requested = Canonical(backupRoot);
        if (ReFS.Within(store.Root, requested) || ReFS.Within(requested, store.Root))
            throw new IOException("The store and local backup root must be disjoint.");
        if (Directory.Exists(requested))
        {
            ReFS.NoLinks(requested);
            // Refuse unrecognized directories before creating a lock file or anything else inside them.
            switch (ReadRootFormat(requested))
            {
                case RootFormat.Valid:
                    RequireArea(requested, SnapshotArea);
                    RequireArea(requested, ObjectsArea);
                    break;
                case RootFormat.Invalid:
                    throw new IOException("Local backup root has an invalid format marker: " + requested);
                case RootFormat.Missing when !IsInitializable(requested):
                    throw new IOException("Local backup root contains unrecognized content: " + requested);
            }
        }
        else if (File.Exists(requested)) throw new IOException("Local backup root is not a directory: " + requested);
        string root = ReFS.PrivateDirectory(requested);
        ReFS.NoLinks(root);
        using var backupGuard = LockRoot(root, ct);
        ReFS.NoLinks(root);
        string snapshotsPath = Path.Combine(root, SnapshotArea);
        string objectsPath = Path.Combine(root, ObjectsArea);
        ChunkStore chunks;
        var format = ReadRootFormat(root);
        if (format == RootFormat.Valid)
        {
            // A recognized root is never silently repaired: missing managed areas fail closed.
            RequireArea(root, SnapshotArea);
            RequireArea(root, ObjectsArea);
            chunks = new ChunkStore(objectsPath);
        }
        else if (format == RootFormat.Missing && IsInitializable(root))
        {
            // Commit root initialization only after both areas exist; an interruption leaves a recognized partial state.
            ReFS.PrivateDirectory(snapshotsPath);
            chunks = new ChunkStore(objectsPath);
            AtomicFiles.Write(Path.Combine(root, FormatName), stream => stream.Write(FormatBytes), overwrite: false);
        }
        else throw new IOException("Local backup root contains unrecognized content: " + root);
        ReFS.NoLinks(snapshotsPath);
        // Build the optional reuse index before taking the store lease; malformed earlier manifests fail
        // closed instead of silently disabling reuse. Nothing is read from the store here.
        ReuseIndex? reuse = options.ReuseVerifiedObjects ? LoadReuseIndex(root, ct) : null;
        // The exclusive store lease keeps heads, manifests, bindings and every planned payload immutable
        // for the whole export. The snapshot manifest is published only after all objects are stored.
        using var storeGuard = store.Enter(ct, exclusive: true);
        var plan = store.LockedBackupPlan(ct);
        var paths = new HashSet<string>(ReFS.PathComparer);
        var storedReceipts = new Dictionary<string, ChunkReceipt>(StringComparer.Ordinal);
        ChunkReceipt CanonicalReceipt(ChunkReceipt receipt)
        {
            if (!storedReceipts.TryGetValue(receipt.Sha256, out var prior))
            {
                storedReceipts.Add(receipt.Sha256, receipt);
                return receipt;
            }
            if (!SameObject(prior, receipt))
                throw new InvalidDataException("The chunk store returned conflicting receipts for " + receipt.Sha256);
            // Equal content keeps one canonical receipt inside a snapshot; NewBytes may differ between Put calls.
            return prior;
        }
        var metadata = new List<LocalBackupEntry>(plan.Metadata.Count);
        long newBytes = 0, payloadBytes = 0, reusedBytes = 0, readBytes = 0;
        int reusedObjects = 0, readObjects = 0, rejectedObjects = 0;
        var recovery = new HashSet<GenerationId>();
        foreach (string source in plan.Metadata.OrderBy(p => p, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!ReFS.Within(source, store.Root)) throw new InvalidDataException("Backup metadata is outside the store: " + source);
            string relative = Path.GetRelativePath(store.Root, source);
            // Workspace bindings are local resume points that contain user directory paths. Their reachable
            // generations are already exported through the plan, but the bindings themselves are never copied.
            if (IsWorkspaceBindingSource(relative))
            {
                var binding = SnapshotStore.Read<Binding>(source);
                recovery.Add(binding.Base);
                recovery.Add(binding.Current);
                continue;
            }
            relative = CheckManifestPath(relative, metadata: true);
            if (!paths.Add(relative)) throw new InvalidDataException("Duplicate local backup path: " + relative);
            var info = InspectSource(source);
            ChunkReceipt receipt;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                receipt = chunks.Put(input, ct);
            CheckReceipt(receipt);
            if (receipt.Length != info.Length) throw new InvalidDataException("Backup metadata changed while reading: " + relative);
            newBytes = checked(newBytes + receipt.NewBytes);
            metadata.Add(new(relative, CanonicalReceipt(receipt), info.Ticks, info.Attributes));
        }
        // Make private workspace-only checkpoints durable on restore without ever reopening an
        // absolute binding on the source machine. Ordinary heads and user pins already protect their tips.
        foreach (var relative in paths)
            if (relative.StartsWith("heads" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                recovery.Remove(SnapshotStore.Read<Pointer>(Path.Combine(store.Root, relative)).Id);
        foreach (var generation in recovery)
        {
            string path = Path.Combine("pins", generation.Key + ".json");
            if (!paths.Add(path)) continue;
            using var pin = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(generation));
            var receipt = chunks.Put(pin, ct);
            newBytes = checked(newBytes + receipt.NewBytes);
            metadata.Add(new(path, CanonicalReceipt(receipt), DateTime.UtcNow.Ticks, 0));
        }
        var files = new List<LocalBackupEntry>();
        foreach (var file in plan.Files.OrderBy(f => f.Sha256, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!ReFS.IsDigest(file.Sha256) || file.Bytes < 0) throw new InvalidDataException("Invalid local backup plan.");
            if (!ReFS.Within(file.Source, store.Root)) throw new InvalidDataException("Backup payload is outside the store: " + file.Source);
            var canonical = InspectSource(file.Source);
            if (canonical.Length != file.Bytes) throw new InvalidDataException("Damaged backup source: " + file.Source);
            string[] restorePaths = file.RestorePaths.OrderBy(p => p, StringComparer.Ordinal).ToArray();
            var restoreInfo = new (long Ticks, FileAttributes Attributes)[restorePaths.Length];
            for (int i = 0; i < restorePaths.Length; i++)
            {
                restorePaths[i] = CheckManifestPath(restorePaths[i], metadata: false);
                if (!paths.Add(restorePaths[i])) throw new InvalidDataException("Duplicate local backup path: " + restorePaths[i]);
                string target = Path.Combine(store.Root, restorePaths[i]);
                var info = InspectSource(target);
                if (info.Length != file.Bytes) throw new InvalidDataException("Damaged backup source: " + target);
                restoreInfo[i] = (info.Ticks, info.Attributes);
            }
            ChunkReceipt receipt = null!;
            bool reused = false;
            // Reuse only when this run has not already stored the digest as metadata content, so the
            // canonical receipt of every digest inside the new snapshot stays unique.
            if (reuse != null && !storedReceipts.ContainsKey(file.Sha256))
            {
                if (reuse.TrySelect(restorePaths, restoreInfo, file.Sha256, file.Bytes, chunks, ct, out var stored, out bool rejected))
                {
                    receipt = stored;
                    reused = true;
                    reusedObjects++;
                    reusedBytes = checked(reusedBytes + file.Bytes);
                }
                else if (rejected) rejectedObjects++;
            }
            if (!reused)
            {
                using (var input = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
                    receipt = chunks.Put(input, ct);
                CheckReceipt(receipt);
                if (!string.Equals(receipt.Sha256, file.Sha256, StringComparison.Ordinal) || receipt.Length != file.Bytes)
                    throw new InvalidDataException("Damaged backup source: " + file.Source);
                newBytes = checked(newBytes + receipt.NewBytes);
                readObjects++;
                readBytes = checked(readBytes + file.Bytes);
            }
            payloadBytes = checked(payloadBytes + file.Bytes);
            ChunkReceipt storedReceipt = CanonicalReceipt(receipt);
            for (int i = 0; i < restorePaths.Length; i++)
                files.Add(new(restorePaths[i], storedReceipt, restoreInfo[i].Ticks, restoreInfo[i].Attributes));
        }
        metadata.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        files.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        var createdUtc = DateTime.UtcNow;
        string id = Guid.NewGuid().ToString("N");
        var unsigned = new LocalBackupSnapshot(SnapshotVersion, id, createdUtc, store.Root, metadata.ToArray(), files.ToArray());
        var manifest = unsigned with { Digest = ContentDigest(unsigned) };
        AtomicFiles.Write(SnapshotPath(root, id), stream =>
        {
            JsonSerializer.Serialize(stream, manifest);
            if (stream.Position > MaxManifestBytes) throw new NotSupportedException("Local backup manifest too large.");
            ct.ThrowIfCancellationRequested();
        }, overwrite: false);
        return new(id, createdUtc, metadata.Count, files.Count, payloadBytes, newBytes)
        {
            Incremental = reuse != null,
            ReusedObjects = reusedObjects,
            ReusedBytes = reusedBytes,
            ReadObjects = readObjects,
            ReadBytes = readBytes,
            RejectedObjects = rejectedObjects
        };
    }

    /// <summary>Return all published snapshots under a backup root, newest first.</summary>
    public static IReadOnlyList<LocalBackupSnapshot> List(string backupRoot, CancellationToken ct = default)
    {
        string root = ExistingRoot(backupRoot);
        using var guard = LockRoot(root, ct);
        return EnumerateSnapshots(root, ct);
    }

    /// <summary>Verify every unique object of a snapshot through the chunk store; a null id selects the newest snapshot.</summary>
    public static LocalBackupVerification Verify(string backupRoot, string? snapshotId = null, CancellationToken ct = default)
    {
        string root = ExistingRoot(backupRoot);
        using var guard = LockRoot(root, ct);
        string id = ResolveSnapshotId(root, snapshotId, ct);
        var manifest = LoadSnapshot(root, id);
        var chunks = new ChunkStore(Path.Combine(root, ObjectsArea));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var entry in manifest.Metadata.Concat(manifest.Files))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(entry.Receipt.Sha256)) continue;
            chunks.CopyTo(entry.Receipt, Stream.Null, ct);
            bytes = checked(bytes + entry.Receipt.Length);
        }
        return new(id, seen.Count, bytes);
    }

    /// <summary>
    /// Reclaim unreferenced objects. Null keeps every existing snapshot. A supplied keep set retains only
    /// those snapshots: every retained object is fully verified before any manifest is removed, so a corrupt
    /// or missing object store fails collection without deleting snapshots. Superseded manifests are removed
    /// before chunk collection, so an interruption can leak objects but never leave a manifest pointing at
    /// reclaimed data. The backup root lock is held throughout.
    /// </summary>
    public static LocalBackupCollection Collect(string backupRoot, IReadOnlyCollection<string>? keepSnapshots = null,
        CancellationToken ct = default)
    {
        string root = ExistingRoot(backupRoot);
        using var guard = LockRoot(root, ct);
        var existing = EnumerateSnapshots(root, ct);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        if (keepSnapshots is null)
        {
            foreach (var snapshot in existing) keep.Add(snapshot.Id);
        }
        else
        {
            foreach (string id in keepSnapshots)
            {
                if (!IsSnapshotId(id)) throw new ArgumentException("Invalid local backup snapshot identifier: " + id, nameof(keepSnapshots));
                keep.Add(id);
            }
            // Validate every requested snapshot before any manifest is removed.
            foreach (string id in keep)
                if (!File.Exists(SnapshotPath(root, id))) throw new FileNotFoundException("Local backup snapshot does not exist: " + id);
        }
        var kept = new List<LocalBackupSnapshot>();
        var dropped = new List<LocalBackupSnapshot>();
        foreach (var snapshot in existing)
            (keep.Contains(snapshot.Id) ? kept : dropped).Add(snapshot);
        var receipts = new Dictionary<string, ChunkReceipt>(StringComparer.Ordinal);
        foreach (var snapshot in kept)
            foreach (var entry in snapshot.Metadata.Concat(snapshot.Files))
            {
                if (receipts.TryGetValue(entry.Receipt.Sha256, out var existingReceipt))
                {
                    // NewBytes is a Put statistic and may differ between snapshots; object identity may not.
                    if (!SameObject(existingReceipt, entry.Receipt))
                        throw new InvalidDataException("Conflicting local backup receipts for " + entry.Receipt.Sha256);
                }
                else receipts.Add(entry.Receipt.Sha256, entry.Receipt);
            }
        // Open the existing object store and verify every retained object before touching any snapshot.
        var chunks = new ChunkStore(Path.Combine(root, ObjectsArea));
        foreach (var receipt in receipts.Values)
        {
            ct.ThrowIfCancellationRequested();
            chunks.CopyTo(receipt, Stream.Null, ct);
        }
        int removed = 0;
        foreach (var snapshot in dropped)
        {
            ct.ThrowIfCancellationRequested();
            string path = SnapshotPath(root, snapshot.Id);
            ReFS.NoLinks(path);
            File.Delete(path);
            removed++;
        }
        chunks.Collect(receipts.Values, ct);
        return new(kept.Count, removed, receipts.Count);
    }

    internal static string Canonical(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string ExistingRoot(string backupRoot)
    {
        string root = Canonical(backupRoot);
        if (Path.GetDirectoryName(root) is null)
            throw new ArgumentException("A local backup root cannot be a volume root.", nameof(backupRoot));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Local backup root does not exist: " + root);
        ReFS.NoLinks(root);
        if (ReadRootFormat(root) != RootFormat.Valid)
            throw new IOException("Not a recognized local backup root: " + root);
        RequireArea(root, SnapshotArea);
        RequireArea(root, ObjectsArea);
        return root;
    }

    private static FileStream LockRoot(string root, CancellationToken ct)
    {
        string gate = Path.Combine(root, LockName);
        if (File.Exists(gate) || Directory.Exists(gate)) ReFS.NoLinks(gate);
        if (Directory.Exists(gate)) throw new IOException("The local backup lock path is a directory.");
        return AtomicFiles.Lock(gate, ct);
    }

    private static string SnapshotPath(string root, string id) => Path.Combine(root, SnapshotArea, id + ".json");

    private static bool IsSnapshotId(string? id)
    {
        if (id is not { Length: 32 }) return false;
        foreach (char c in id)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    private static string ResolveSnapshotId(string root, string? snapshotId, CancellationToken ct)
    {
        if (snapshotId is not null)
        {
            if (!IsSnapshotId(snapshotId)) throw new ArgumentException("Invalid local backup snapshot identifier.", nameof(snapshotId));
            return snapshotId;
        }
        var snapshots = EnumerateSnapshots(root, ct);
        if (snapshots.Length == 0) throw new FileNotFoundException("The local backup root contains no snapshots.");
        return snapshots[0].Id;
    }

    private static LocalBackupSnapshot[] EnumerateSnapshots(string root, CancellationToken ct)
    {
        string area = Path.Combine(root, SnapshotArea);
        ReFS.NoLinks(area);
        var result = new List<LocalBackupSnapshot>();
        foreach (string path in Directory.EnumerateFiles(area, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            string id = Path.GetFileNameWithoutExtension(path);
            if (!IsSnapshotId(id)) throw new InvalidDataException("Invalid local backup snapshot file: " + Path.GetFileName(path));
            result.Add(LoadSnapshot(root, id));
        }
        return result.OrderByDescending(snapshot => snapshot.CreatedUtc).ThenBy(snapshot => snapshot.Id, StringComparer.Ordinal).ToArray();
    }

    private static LocalBackupSnapshot LoadSnapshot(string root, string id)
    {
        if (!IsSnapshotId(id)) throw new ArgumentException("Invalid local backup snapshot identifier.", nameof(id));
        string path = SnapshotPath(root, id);
        ReFS.NoLinks(path);
        LocalBackupSnapshot? manifest;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaxManifestBytes) throw new InvalidDataException("Invalid local backup manifest size.");
            manifest = JsonSerializer.Deserialize<LocalBackupSnapshot>(stream);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Malformed local backup manifest: " + id, e);
        }
        if (manifest is null) throw new InvalidDataException("Missing local backup manifest: " + id);
        ValidateManifest(manifest, id);
        return manifest;
    }

    private static void ValidateManifest(LocalBackupSnapshot manifest, string expectedId)
    {
        if (manifest.Version != SnapshotVersion) throw new InvalidDataException("Unsupported local backup manifest version.");
        if (manifest.Id != expectedId || !IsSnapshotId(manifest.Id)) throw new InvalidDataException("Local backup snapshot identifier mismatch.");
        if (manifest.CreatedUtc.Kind != DateTimeKind.Utc) throw new InvalidDataException("Invalid local backup creation time.");
        if (string.IsNullOrWhiteSpace(manifest.StoreRoot)) throw new InvalidDataException("Missing local backup source store.");
        if (manifest.Metadata is null || manifest.Files is null) throw new InvalidDataException("Incomplete local backup manifest.");
        if (!ReFS.IsDigest(manifest.Digest)) throw new InvalidDataException("Invalid local backup manifest checksum.");
        var paths = new HashSet<string>(ReFS.PathComparer);
        var receipts = new Dictionary<string, ChunkReceipt>(StringComparer.Ordinal);
        ValidateEntries(manifest.Metadata, metadata: true, paths, receipts);
        ValidateEntries(manifest.Files, metadata: false, paths, receipts);
        if (!string.Equals(ContentDigest(manifest), manifest.Digest, StringComparison.Ordinal))
            throw new InvalidDataException("Local backup manifest checksum mismatch.");
    }

    private static void ValidateEntries(LocalBackupEntry[] entries, bool metadata, HashSet<string> paths,
        Dictionary<string, ChunkReceipt> receipts)
    {
        foreach (var entry in entries)
        {
            if (entry is null || entry.Path is null || entry.Receipt is null)
                throw new InvalidDataException("Incomplete local backup entry.");
            string path = CheckManifestPath(entry.Path, metadata);
            if (!paths.Add(path)) throw new InvalidDataException("Duplicate local backup path: " + path);
            var receipt = entry.Receipt;
            CheckReceipt(receipt);
            if (receipts.TryGetValue(receipt.Sha256, out var existing))
            {
                // One content digest has one canonical receipt inside a manifest; any difference is corruption.
                if (!SameReceipt(existing, receipt))
                    throw new InvalidDataException("Conflicting local backup receipts for " + receipt.Sha256);
            }
            else receipts.Add(receipt.Sha256, receipt);
            if (entry.LastWriteUtcTicks < 0 || entry.LastWriteUtcTicks > DateTime.MaxValue.Ticks)
                throw new InvalidDataException("Invalid local backup timestamp: " + path);
            if ((entry.Attributes & ~PreservedAttributes) != 0)
                throw new InvalidDataException("Unsupported local backup attributes: " + path);
        }
    }

    // Manifest paths are untrusted input. Require one canonical store-relative layout, reject alternate
    // separators, traversal, device names, workspace bindings and anything outside a Store backup layout.
    internal static string CheckManifestPath(string? path, bool metadata)
    {
        if (string.IsNullOrEmpty(path)) throw new InvalidDataException("Missing local backup path.");
        string normalized;
        try { normalized = ReFS.CheckedRelative(path); }
        catch (ArgumentException e) { throw new InvalidDataException("Invalid local backup path: " + path, e); }
        if (!string.Equals(normalized, path, StringComparison.Ordinal))
            throw new InvalidDataException("Unnormalized local backup path: " + path);
        string[] parts = path.Split(Path.DirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
            foreach (string part in parts)
                if (IsReservedName(part)) throw new InvalidDataException("Reserved local backup path: " + path);
        if (metadata ? !IsMetadataPath(parts) : !IsPayloadPath(parts))
            throw new InvalidDataException("Invalid local backup path: " + path);
        return normalized;
    }

    // Workspace binding files are excluded from backups because they point at user workspace directories.
    // Recognize only the exact canonical binding shape; anything else still goes through path validation.
    private static bool IsWorkspaceBindingSource(string relative)
    {
        string normalized;
        try { normalized = ReFS.CheckedRelative(relative); }
        catch (ArgumentException) { return false; }
        if (!string.Equals(normalized, relative, StringComparison.Ordinal)) return false;
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        if (!IsWorkspaceBindingPath(parts)) return false;
        if (OperatingSystem.IsWindows() && parts.Any(IsReservedName)) return false;
        return true;
    }

    private static bool IsMetadataPath(string[] parts) => parts[0] switch
    {
        "format" => parts.Length == 1,
        "heads" => parts.Length == 2 && IsJsonKey(parts[1], 64, upper: true),
        "pins" => parts.Length == 2 && IsJsonKey(parts[1], 32, upper: false),
        "generations" => parts.Length == 3 && IsHexKey(parts[1], 32, upper: false) && parts[2] is "manifest.bin" or "data.reclaimed",
        _ => false
    };

    private static bool IsPayloadPath(string[] parts) => parts.Length >= 4 && parts[0] == "generations" &&
        IsHexKey(parts[1], 32, upper: false) && parts[2] == "files";

    private static bool IsWorkspaceBindingPath(string[] parts) =>
        parts.Length == 2 && parts[0] == "workspaces" && IsJsonKey(parts[1], 64, upper: true);

    private static bool IsJsonKey(string name, int length, bool upper) =>
        name.Length == length + 5 && name.EndsWith(".json", StringComparison.Ordinal) && IsHexKey(name[..length], length, upper);

    private static bool IsHexKey(string value, int length, bool upper)
    {
        if (value.Length != length) return false;
        foreach (char c in value)
            if (upper ? c is not ((>= '0' and <= '9') or (>= 'A' and <= 'F'))
                : c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    private static bool IsReservedName(string segment) => SharedDependencies.IsDeviceName(segment);

    private static void CheckReceipt(ChunkReceipt receipt)
    {
        if (!ReFS.IsDigest(receipt.Sha256) || !ReFS.IsDigest(receipt.MerkleRoot) || receipt.Length < 0 ||
            receipt.ChunkCount < 0 || receipt.NewBytes < 0 || receipt.NewBytes > receipt.Length)
            throw new InvalidDataException("Invalid local backup receipt.");
    }

    private static bool SameObject(ChunkReceipt left, ChunkReceipt right) =>
        string.Equals(left.Sha256, right.Sha256, StringComparison.Ordinal) && left.Length == right.Length &&
        left.ChunkCount == right.ChunkCount && string.Equals(left.MerkleRoot, right.MerkleRoot, StringComparison.Ordinal);

    private static bool SameReceipt(ChunkReceipt left, ChunkReceipt right) =>
        SameObject(left, right) && left.NewBytes == right.NewBytes;

    private static string ContentDigest(LocalBackupSnapshot manifest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, manifest.Version);
        Append(hash, manifest.Id);
        Append(hash, manifest.CreatedUtc.Ticks);
        Append(hash, manifest.StoreRoot);
        AppendEntries(hash, manifest.Metadata);
        AppendEntries(hash, manifest.Files);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendEntries(IncrementalHash hash, LocalBackupEntry[] entries)
    {
        Append(hash, entries.Length);
        foreach (var entry in entries)
        {
            Append(hash, entry.Path);
            Append(hash, entry.Receipt.Sha256);
            Append(hash, entry.Receipt.Length);
            Append(hash, entry.Receipt.MerkleRoot);
            Append(hash, entry.Receipt.NewBytes);
            Append(hash, entry.Receipt.ChunkCount);
            Append(hash, entry.LastWriteUtcTicks);
            Append(hash, (int)entry.Attributes);
        }
    }

    private static void Append(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void Append(IncrementalHash hash, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static void Append(IncrementalHash hash, string? value)
    {
        if (value is null)
        {
            Append(hash, -1);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Append(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private enum RootFormat { Missing, Valid, Invalid }

    private static RootFormat ReadRootFormat(string root)
    {
        string path = Path.Combine(root, FormatName);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return RootFormat.Missing; }
        catch (DirectoryNotFoundException) { return RootFormat.Missing; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            return RootFormat.Invalid;
        try
        {
            ReFS.NoLinks(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != FormatBytes.Length) return RootFormat.Invalid;
            var bytes = new byte[FormatBytes.Length];
            stream.ReadExactly(bytes);
            return bytes.AsSpan().SequenceEqual(FormatBytes) ? RootFormat.Valid : RootFormat.Invalid;
        }
        catch (IOException) { return RootFormat.Invalid; }
        catch (UnauthorizedAccessException) { return RootFormat.Invalid; }
    }

    private static void RequireArea(string root, string area)
    {
        string path = Path.Combine(root, area);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("The local backup root is missing its " + area + " directory: " + root);
        ReFS.NoLinks(path);
    }

    // A new backup root may be created in an empty directory or resume an initialization that crashed before
    // the format marker was committed. Existing user content is never adopted.
    private static bool IsInitializable(string root)
    {
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            {
                string name = Path.GetFileName(entry);
                var attributes = File.GetAttributes(entry);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
                if (ReFS.PathComparer.Equals(name, LockName))
                {
                    if ((attributes & FileAttributes.Directory) != 0 || new FileInfo(entry).Length != 0) return false;
                }
                else if (ReFS.PathComparer.Equals(name, SnapshotArea))
                {
                    if ((attributes & FileAttributes.Directory) == 0 || Directory.EnumerateFileSystemEntries(entry).Any()) return false;
                }
                else if (ReFS.PathComparer.Equals(name, ObjectsArea))
                {
                    if ((attributes & FileAttributes.Directory) == 0 || !IsInitializableObjects(entry)) return false;
                }
                else if (IsMarkerTemp(name))
                {
                    if ((attributes & FileAttributes.Directory) != 0) return false;
                }
                else return false;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // Recognize an object directory left behind by an initialization that crashed after the chunk store
    // was created but before the backup root marker was committed. It contains no payload or recipe yet.
    private static bool IsInitializableObjects(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            string name = Path.GetFileName(entry);
            var attributes = File.GetAttributes(entry);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
            if (ReFS.PathComparer.Equals(name, ".chunks.lock"))
            {
                if ((attributes & FileAttributes.Directory) != 0 || new FileInfo(entry).Length != 0) return false;
            }
            else if (ReFS.PathComparer.Equals(name, "format"))
            {
                if ((attributes & FileAttributes.Directory) != 0 || new FileInfo(entry).Length is <= 0 or > 128) return false;
            }
            else if (ReFS.PathComparer.Equals(name, "chunks") || ReFS.PathComparer.Equals(name, "recipes"))
            {
                if ((attributes & FileAttributes.Directory) == 0 || Directory.EnumerateFileSystemEntries(entry).Any()) return false;
            }
            else return false;
        }
        return true;
    }

    private static bool IsMarkerTemp(string name)
    {
        string prefix = "." + FormatName + ".", suffix = ".tmp";
        return name.Length == prefix.Length + 32 + suffix.Length && name.StartsWith(prefix, StringComparison.Ordinal) &&
            name.EndsWith(suffix, StringComparison.Ordinal) && IsHexKey(name.Substring(prefix.Length, 32), 32, upper: false);
    }

    private static (long Length, long Ticks, FileAttributes Attributes) InspectSource(string path)
    {
        ReFS.NoLinks(path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Backup source is not a regular file: " + path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Backup source is missing.", path);
        return (info.Length, info.LastWriteTimeUtc.Ticks, attributes & PreservedAttributes);
    }
}
