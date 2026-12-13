using System.Collections.Concurrent;

namespace FuFuReFS;

/// <summary>
/// Receives tree entries from <see cref="ReFS.CloneDirectory"/> while it enumerates the source, so a manifest does
/// not need a second namespace walk. Clone workers call <see cref="Add"/> concurrently from several threads, in no
/// particular order; implementations must be thread-safe. Paths are relative to the clone source root and use
/// platform separators. Attach a sink only to a clone that is expected to finish: a failed clone leaves the sink with
/// a partial tree that the caller must discard.
/// </summary>
public interface IManifestSink
{
    /// <summary>Adds one tracked or snapshot-only entry. Rejected entries never reach the sink.</summary>
    void Add(TreeEntry entry);
}

/// <summary>
/// A thread-safe <see cref="IManifestSink"/> that collects the entries of one CloneDirectory call and builds an
/// immutable <see cref="TreeManifest"/> from them. Entry marks and shapes match ReFS.CaptureManifest of the same
/// source, including file identities and link targets, because the clone uses the identity-aware enumeration when a
/// sink is attached.
/// </summary>
public sealed class ManifestSink : IManifestSink
{
    private readonly ConcurrentQueue<TreeEntry> entries = new();
    private long count, snapshotOnly;

    /// <summary>When true, <see cref="Build"/> reads every regular file and fills in its SHA-256.</summary>
    public bool HashContents { get; }
    public long Count => Interlocked.Read(ref count);
    /// <summary>Number of recorded entries whose policy was SnapshotOnly.</summary>
    public long SnapshotOnlyCount => Interlocked.Read(ref snapshotOnly);

    public ManifestSink(bool hashContents = false) => HashContents = hashContents;

    public void Add(TreeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entries.Enqueue(entry);
        Interlocked.Increment(ref count);
        if (entry.SnapshotOnly) Interlocked.Increment(ref snapshotOnly);
    }

    /// <summary>
    /// Builds the manifest after the clone has completed; adding entries while it runs loses them. The source must
    /// stay stable, exactly like ReFS.CaptureManifest(hashContents: true). <paramref name="sourceRoot"/> is the clone
    /// source root (or an identical layout) and is required when <see cref="HashContents"/> is true.
    /// </summary>
    public TreeManifest Build(string? sourceRoot = null, CancellationToken cancellationToken = default)
    {
        var items = entries.ToArray();
        if (HashContents)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceRoot);
            string root = Path.GetFullPath(sourceRoot);
            var parallel = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8)
            };
            Parallel.For(0, items.Length, parallel, i =>
            {
                var item = items[i];
                if (item.Kind == EntryKind.File && item.Sha256 is null)
                    items[i] = item with { Sha256 = ReFS.HashFile(Path.Combine(root, item.RelativePath), cancellationToken) };
            });
        }
        return new TreeManifest(items, HashContents);
    }
}
