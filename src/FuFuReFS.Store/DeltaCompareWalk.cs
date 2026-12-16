namespace FuFuReFS.Store;

/// <summary>The two folded change paths and the shared history of one comparison.</summary>
/// <param name="Common">Deepest generation present on both storage chains.</param>
/// <param name="From">Generations above <paramref name="Common"/> on the first chain, newest first.</param>
/// <param name="To">Generations above <paramref name="Common"/> on the second chain, newest first.</param>
/// <param name="Overlay">First generation on either chain that rebinds identities through a fork overlay.</param>
internal sealed record DeltaPath(Revision Common, IReadOnlyList<Revision> From, IReadOnlyList<Revision> To, Revision? Overlay);

// Storage-chain navigation for the delta comparison. Each manifest is read once per call through the
// checksum-validated reader and every followed storage parent must sit exactly one depth below its child,
// like the chain validation of a complete replay. No directory index and no manifest tree is built.
internal sealed class DeltaChainWalk(SnapshotStore store, CancellationToken ct)
{
    private readonly Dictionary<GenerationId, Revision> revisions = [];

    internal Revision Read(GenerationId id)
    {
        ct.ThrowIfCancellationRequested();
        if (revisions.TryGetValue(id, out var known)) return known;
        var revision = store.ReadRevision(id);
        revisions.Add(id, revision);
        return revision;
    }

    /// <summary>The storage parent of a generation, verified against its storage depth.</summary>
    internal Revision Parent(Revision child)
    {
        if (child.StorageParent is not { } parent) throw new InvalidDataException("Broken generation chain.");
        var older = Read(parent);
        if (older.Depth + 1 != child.Depth) throw new InvalidDataException("Broken generation chain.");
        return older;
    }

    /// <summary>Walks both storage chains once and returns the deepest shared generation with the generations
    /// that separate each end from it. Null when the chains never meet. The shared history is walked to its
    /// root as well: the fold must know whether any generation on the two chains rebinds identities, and that
    /// walk verifies the remaining depth links of both chains.</summary>
    internal DeltaPath? Find(GenerationId from, GenerationId to)
    {
        var fromPath = new List<Revision>();
        var toPath = new List<Revision>();
        var left = Read(from);
        var right = Read(to);
        while (left.Depth > right.Depth) { fromPath.Add(left); left = Parent(left); }
        while (right.Depth > left.Depth) { toPath.Add(right); right = Parent(right); }
        while (left.Id != right.Id)
        {
            fromPath.Add(left);
            toPath.Add(right);
            // Equal depths and different identifiers: two roots that share nothing.
            if (left.StorageParent is null || right.StorageParent is null) return null;
            left = Parent(left);
            right = Parent(right);
        }
        Revision? overlay = null;
        for (var step = left; ;)
        {
            ct.ThrowIfCancellationRequested();
            if (step.Fork?.ParentIds is not null) { overlay = step; break; }
            if (step.StorageParent is null) break;
            step = Parent(step);
        }
        if (overlay is null)
            foreach (var revision in fromPath.Concat(toPath))
                if (revision.Fork?.ParentIds is not null) { overlay = revision; break; }
        return new(left, fromPath, toPath, overlay);
    }
}
