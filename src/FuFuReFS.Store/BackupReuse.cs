namespace FuFuReFS.Store;

/// <summary>Options for <see cref="LocalBackup.Backup(SnapshotStore, string, LocalBackupOptions, CancellationToken)"/>.</summary>
public sealed record LocalBackupOptions
{
    /// <summary>The default strict export: every planned source file is opened, hashed and chunked.</summary>
    public static LocalBackupOptions Strict { get; } = new();

    /// <summary>Explicit opt-in to verified reuse of payload objects stored by earlier snapshots.</summary>
    public static LocalBackupOptions Incremental { get; } = new() { ReuseVerifiedObjects = true };

    /// <summary>
    /// Opt in to skipping the source read and chunking for a generation owner payload that an earlier
    /// snapshot under the same backup root already exported, when the recorded restore path, content digest,
    /// length, last-write tick and portable attributes still match the current source. Metadata is always
    /// read and chunked from source. Before a receipt is reused the stored recipe, every chunk, the Merkle
    /// root and the whole-file SHA-256 are verified through the chunk store under the backup root lock; an
    /// object that fails verification is never reused and the export falls back to a source read, which
    /// rejects a damaged stored object instead of publishing a new snapshot that references it.
    /// </summary>
    /// <remarks>
    /// Trust boundary: reuse trusts that generation owner payload files are immutable while the exclusive
    /// store lease is held. A direct edit of a store payload that also preserves its size, timestamp and
    /// attributes is caught by the strict default export, not by reuse. Previous snapshot manifests are
    /// treated as untrusted input and fully validated; only their object locators are reused, never their
    /// authority over the content digest. No new on-disk state is introduced, so older readers, restore,
    /// verification and collection keep working unchanged.
    /// </remarks>
    public bool ReuseVerifiedObjects { get; init; }
}

public static partial class LocalBackup
{
    /// <summary>
    /// Receipts published by earlier snapshots under one backup root, keyed by their validated restore
    /// path. Only generation owner payload paths ever appear in <c>Files</c>, so every hit is an immutable
    /// owner; metadata paths are never indexed. The index lives only in memory.
    /// </summary>
    private sealed class ReuseIndex
    {
        private readonly Dictionary<string, List<LocalBackupEntry>> entries = new(StringComparer.Ordinal);

        internal static ReuseIndex Load(string root, CancellationToken ct)
        {
            var index = new ReuseIndex();
            foreach (var snapshot in EnumerateSnapshots(root, ct))
            {
                foreach (var entry in snapshot.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!index.entries.TryGetValue(entry.Path, out var known))
                        index.entries.Add(entry.Path, known = new List<LocalBackupEntry>());
                    // NewBytes is a Put statistic that differs between snapshots; identity may not.
                    if (!known.Exists(prior => SameObject(prior.Receipt, entry.Receipt) &&
                        prior.LastWriteUtcTicks == entry.LastWriteUtcTicks && prior.Attributes == entry.Attributes))
                        known.Add(entry);
                }
            }
            return index;
        }

        /// <summary>
        /// Select a stored receipt for a planned payload after verifying the stored object. A candidate
        /// requires every restore path to have been exported before with the planned digest, length and the
        /// exact current source timestamp and attributes. <paramref name="rejected"/> reports that a candidate
        /// existed but its stored object failed verification.
        /// </summary>
        internal bool TrySelect(string[] paths, (long Ticks, FileAttributes Attributes)[] sources, string sha,
            long length, ChunkStore chunks, CancellationToken ct, out ChunkReceipt receipt, out bool rejected)
        {
            receipt = null!;
            rejected = false;
            if (paths.Length == 0 || paths.Length != sources.Length) return false;
            if (!entries.TryGetValue(paths[0], out var first)) return false;
            var candidates = new List<LocalBackupEntry>();
            foreach (var prior in first)
                if (PriorMatches(prior, sha, length, sources[0])) candidates.Add(prior);
            if (candidates.Count == 0) return false;
            for (int i = 1; i < paths.Length; i++)
                if (!entries.TryGetValue(paths[i], out var known) ||
                    !known.Exists(prior => PriorMatches(prior, sha, length, sources[i]))) return false;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Full stored-object verification: chunk lengths, chunk SHA-256, Merkle root and file SHA-256.
                    chunks.CopyTo(candidate.Receipt, Stream.Null, ct);
                }
                catch (Exception e) when (e is InvalidDataException or IOException)
                {
                    // Never reuse a damaged object. The caller reads the source instead.
                    rejected = true;
                    continue;
                }
                receipt = candidate.Receipt with { NewBytes = 0 };
                return true;
            }
            return false;
        }

        private static bool PriorMatches(LocalBackupEntry prior, string sha, long length,
            (long Ticks, FileAttributes Attributes) source) =>
            string.Equals(prior.Receipt.Sha256, sha, StringComparison.Ordinal) &&
            prior.Receipt.Length == length && prior.LastWriteUtcTicks == source.Ticks &&
            prior.Attributes == source.Attributes;
    }

    private static ReuseIndex LoadReuseIndex(string root, CancellationToken ct) => ReuseIndex.Load(root, ct);
}
