namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // One slot per store. A reader retains the entire immutable view even if another generation replaces it.
    // A newly written full revision can skip decoding, but must still pass normal index/tree validation once.
    private readonly record struct ManifestStamp(GenerationId Id, byte[] Digest);
    private sealed record ReadView(ManifestStamp[] Chain, IReadOnlyDictionary<string, Item>? Items, Revision? Initial);
    private volatile ReadView? readView;
    private readonly object readLoadGate = new();

    private void RememberInitial(Revision initial, byte[] digest)
    {
        if (Options.ReadIndexCacheEntries > 0 && initial.Updates.Length <= Options.ReadIndexCacheEntries)
            readView = new([new(initial.Id, digest)], null, initial);
    }

    private ManifestStamp[]? RememberIndex(DirectoryIndex index, List<ManifestStamp>? chain, bool sharedWithWriter)
    {
        if (chain == null || index.Items.Count > Options.ReadIndexCacheEntries || chain.Count > Options.ReadIndexCacheEntries)
            return null;
        // A small delta tip may have removed most of a very large base. Don't retain the oversized table.
        // Items are immutable. A workspace must never be able to mutate the reader's dictionary.
        var items = index.Items;
        if (sharedWithWriter || items.EnsureCapacity(0) > Options.ReadIndexCacheEntries)
            items = new Dictionary<string, Item>(items, ReFS.PathComparer);
        var proof = chain.ToArray();
        readView = new(proof, items, null);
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
        if (Options.ReadIndexCacheEntries == 0) return LoadAvailable(id).Items;
        EnsureAvailable(id);
        var view = readView;
        if (view?.Items != null && view.Chain[0].Id == id && Matches(view.Chain, ct)) return view.Items;

        // Coalesce concurrent misses. Neither file consumers nor VisitFiles callbacks run under this lock.
        lock (readLoadGate)
        {
            ct.ThrowIfCancellationRequested();
            var current = readView;
            if (!ReferenceEquals(current, view) && current?.Items != null && current.Chain[0].Id == id && Matches(current.Chain, ct))
                return current.Items;
            var chain = new List<ManifestStamp>();
            var index = LoadIndex(id, requireAvailable: false, out _, chain);
            RememberIndex(index, chain, sharedWithWriter: false);
            return index.Items;
        }
    }
}
