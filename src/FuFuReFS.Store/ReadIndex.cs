namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // One slot per store. A reader retains the entire immutable view even if another generation replaces it.
    // Only a view built by LoadIndex can supply a validated tree. A seed from Initialize can skip
    // decoding after a checksum match, but still needs the first index and namespace validation.
    private readonly record struct ManifestStamp(GenerationId Id, byte[] Digest);
    private sealed record ReadView(ManifestStamp[] Chain, IReadOnlyDictionary<string, Item>? Items, Revision? Initial,
        TreeManifest? Tree = null);
    private volatile ReadView? readView;
    private readonly object readLoadGate = new();

    private void RememberInitial(Revision initial, byte[] digest)
    {
        if (Options.ReadIndexCacheEntries > 0 && initial.Updates.Length <= Options.ReadIndexCacheEntries)
            readView = new([new(initial.Id, digest)], null, initial);
    }

    private ManifestStamp[]? RememberIndex(DirectoryIndex index, Revision tip, List<ManifestStamp>? chain, bool sharedWithWriter)
    {
        if (chain == null || index.Items.Count > Options.ReadIndexCacheEntries || chain.Count > Options.ReadIndexCacheEntries)
            return null;
        // A small delta tip may have removed most of a very large base. Don't retain the oversized table.
        // Items are immutable. A workspace must never be able to mutate the reader's dictionary.
        var items = index.Items;
        if (sharedWithWriter || items.EnsureCapacity(0) > Options.ReadIndexCacheEntries)
            items = new Dictionary<string, Item>(items, ReFS.PathComparer);
        var proof = chain.ToArray();
        // Only retain full, canonical roots. A delta may retain far more entries than its visible tree.
        var full = tip.StorageParent == null && tip.Updates.Length == items.Count && tip.Removed.Length == 0 && tip.Fork == null;
        readView = new(proof, items, full ? tip : null, index.Tree());
        return proof;
    }

    // Called under Enter(). CurrentOnly can replace the tip and retire its old parents in another process.
    // Check newest first and stop on a changed digest before touching a potentially removed parent.
    private bool Matches(ManifestStamp[] chain, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.ValidateReadIndex);
        foreach (var stamp in chain)
        {
            ct.ThrowIfCancellationRequested();
            string path = ManifestPath(stamp.Id);
            ReFS.NoLinks(path);
            using var file = File.OpenRead(path);
            var actual = VerifyManifest(file, false, out _);
            if (!actual.AsSpan().SequenceEqual(stamp.Digest)) return false;
        }
        return true;
    }

    private IReadOnlyDictionary<string, Item> ReadItems(GenerationId id, CancellationToken ct = default)
    {
        EnsureAvailable(id);
        return ReadSnapshot(id, ct).Items;
    }

    // Metadata remains accessible on a retained generation whose payloads expired. File readers
    // and forks check availability separately, even for an identical, fully validated chain.
    private (IReadOnlyDictionary<string, Item> Items, TreeManifest Tree) ReadSnapshot(GenerationId id, CancellationToken ct)
    {
        if (Options.ReadIndexCacheEntries == 0)
        {
            var uncached = Load(id);
            return (uncached.Items, uncached.Tree());
        }
        var view = readView;
        if (view?.Items != null && view.Chain[0].Id == id && Matches(view.Chain, ct)) return (view.Items, view.Tree!);

        // Coalesce concurrent misses. Neither file consumers nor VisitFiles callbacks run under this lock.
        lock (readLoadGate)
        {
            ct.ThrowIfCancellationRequested();
            var current = readView;
            if (!ReferenceEquals(current, view) && current?.Items != null && current.Chain[0].Id == id && Matches(current.Chain, ct))
                return (current.Items, current.Tree!);
            var chain = new List<ManifestStamp>();
            var index = LoadIndex(id, requireAvailable: false, out var tip, chain);
            RememberIndex(index, tip, chain, sharedWithWriter: false);
            return (index.Items, index.Tree());
        }
    }

    // A fork needs its own mutable identity and child tables. Full roots can share just the immutable
    // records and sorted tree. For a delta, reload the actual revision (including any parent vector).
    private (Revision, DirectoryIndex) LoadForkIndex(GenerationId id, CancellationToken ct)
    {
        ReadView? FindRoot()
        {
            var view = readView;
            return view?.Initial?.Id == id && view.Items != null && Matches(view.Chain, ct) ? view : null;
        }
        var root = FindRoot();
        if (root == null)
        {
            lock (readLoadGate)
            {
                ct.ThrowIfCancellationRequested();
                root = FindRoot();
                if (root == null)
                {
                    var chain = new List<ManifestStamp>();
                    var index = LoadIndex(id, requireAvailable: false, out var tip, chain);
                    if (tip.StorageParent == null) RememberIndex(index, tip, chain, sharedWithWriter: true);
                    return (tip, index);
                }
            }
        }
        return (root.Initial!, DirectoryIndex.FromSnapshot(root.Items!, root.Tree!, ct));
    }
}
