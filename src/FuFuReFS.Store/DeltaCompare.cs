namespace FuFuReFS.Store;

/// <summary>How one generational logical diff was answered.</summary>
public enum GenerationDeltaMode
{
    /// <summary>Both ends were folded to their common storage ancestor, so only the change paths of the two
    /// storage deltas were read. Neither side was replayed into a complete directory index.</summary>
    Delta = 0,
    /// <summary>Both complete manifests were replayed and compared because the fold declined the query.
    /// <see cref="GenerationDeltaResult.Fallback"/> names the reason.</summary>
    Full = 1
}

/// <summary>Why the change-path fold declined a query and the complete logical comparison answered instead.</summary>
public enum GenerationDeltaFallback
{
    /// <summary>The fold answered; no complete comparison was needed.</summary>
    None = 0,
    /// <summary>The two storage chains share no generation, so no common ancestor bounds the change paths.</summary>
    DisjointStorageChains = 1,
    /// <summary>A generation on one of the two chains carries a fork identity overlay. Replaying that overlay
    /// rebinds the stored file identity of every inherited entry, which only the complete replay reproduces.</summary>
    ForkIdentityOverlay = 2
}

/// <summary>Bounds for one delta-accelerated logical diff.</summary>
public sealed record GenerationDeltaOptions
{
    /// <summary>Also report snapshot-only entries, exactly like <see cref="SnapshotStore.DiffLogical"/>.
    /// Default false.</summary>
    public bool IncludeSnapshotOnly { get; init; }
}

/// <summary>Outcome of one delta-accelerated logical diff between two generations. The changes are the same
/// list <see cref="SnapshotStore.DiffLogical"/> returns: same entries, names, order and snapshot-only rule.
/// Whether the change-path fold or the complete comparison answered is always observable.</summary>
public sealed record GenerationDeltaResult
{
    /// <summary>First generation; its entries are the <see cref="TreeChange.Before"/> side.</summary>
    public required GenerationId From { get; init; }
    /// <summary>Second generation; its entries are the <see cref="TreeChange.After"/> side.</summary>
    public required GenerationId To { get; init; }
    public required IReadOnlyList<TreeChange> Changes { get; init; }
    public required GenerationDeltaMode Mode { get; init; }
    /// <summary><see cref="GenerationDeltaFallback.None"/> exactly when <see cref="Mode"/> is Delta.</summary>
    public required GenerationDeltaFallback Fallback { get; init; }
    /// <summary>Explains the fallback in one sentence; null when the fold answered.</summary>
    public string? FallbackReason { get; init; }
    /// <summary>Deepest generation present on both storage chains, or null when the chains never meet.</summary>
    public GenerationId? CommonAncestor { get; init; }
    /// <summary>Generations folded for <see cref="From"/> down to the common ancestor, excluding that ancestor.
    /// Zero when the complete comparison answered.</summary>
    public int FromGenerations { get; init; }
    /// <summary>Generations folded for <see cref="To"/> down to the common ancestor, excluding that ancestor.
    /// Zero when the complete comparison answered.</summary>
    public int ToGenerations { get; init; }
    /// <summary>Distinct names either folded generation changed, including names whose value equals the other
    /// end again afterwards. Zero when the complete comparison answered.</summary>
    public int FoldedPaths { get; init; }
}

public sealed partial class SnapshotStore
{
    /// <summary>Logical diff of two generations answered from the storage deltas of both ends up to their
    /// common storage ancestor. Every reported path is named by one of the two folded change sets, so only
    /// the names those deltas touch are resolved: each manifest of the two chains is read once, and no
    /// directory index, child table or manifest tree with its directory hashes is ever built. A path that a
    /// folded generation deleted compares against the ancestor state, and a path whose value was restored to
    /// its ancestor entry cancels out like it does in the complete comparison. The result is exactly
    /// <see cref="DiffLogical"/> for both <see cref="GenerationDeltaMode.Delta"/> and
    /// <see cref="GenerationDeltaMode.Full"/>; disjoint storage chains and fork identity overlays decline the
    /// fold and report the complete comparison they fell back to. Every manifest read is checksum validated
    /// and every followed storage parent is depth checked like a complete replay, but the fold never rebuilds
    /// the namespaces it does not touch, so damage confined to an unrelated entry is reported by a complete
    /// comparison rather than here.</summary>
    public GenerationDeltaResult DiffLogicalDelta(GenerationId from, GenerationId to,
        GenerationDeltaOptions? options = null, CancellationToken ct = default)
    {
        _ = from.Key;
        _ = to.Key;
        options ??= new();
        using var access = Enter(ct);
        var walk = new DeltaChainWalk(this, ct);
        var delta = walk.Find(from, to);
        // The complete comparison answers every declined query, so a fallback is never a partial answer.
        GenerationDeltaResult Full(GenerationDeltaFallback fallback, string reason)
        {
            ct.ThrowIfCancellationRequested();
            var before = Load(from).Tree();
            ct.ThrowIfCancellationRequested();
            var after = Load(to).Tree();
            ct.ThrowIfCancellationRequested();
            var changes = before.Compare(after, options.IncludeSnapshotOnly);
            ct.ThrowIfCancellationRequested();
            return new GenerationDeltaResult
            {
                From = from, To = to, Changes = changes, Mode = GenerationDeltaMode.Full,
                Fallback = fallback, FallbackReason = reason, CommonAncestor = delta?.Common.Id
            };
        }
        if (delta is null)
            return Full(GenerationDeltaFallback.DisjointStorageChains,
                "The two storage chains share no generation, so no common ancestor bounds the folded change paths.");
        if (delta.Overlay is { } overlay)
            return Full(GenerationDeltaFallback.ForkIdentityOverlay,
                "Generation " + overlay.Id + " carries a fork identity overlay; only a complete replay reproduces its rebound entries.");

        var fromStates = new Dictionary<string, Item?>(ReFS.PathComparer);
        var toStates = new Dictionary<string, Item?>(ReFS.PathComparer);
        var folded = new HashSet<string>(ReFS.PathComparer);
        void Fold(IReadOnlyList<Revision> chain, Dictionary<string, Item?> states)
        {
            // Newest generation first: the first mention of a name decides its state at that end. Inside one
            // generation an update wins over a removal and the last duplicate update wins, exactly like
            // ReplayIndex replays a storage chain into a directory index.
            foreach (var revision in chain)
            {
                ct.ThrowIfCancellationRequested();
                HashSet<string>? decided = null;
                foreach (var item in revision.Updates)
                {
                    ValidateItem(item);
                    string name = item.Path;
                    folded.Add(name);
                    if (decided?.Contains(name) != true && states.ContainsKey(name)) continue;
                    states[name] = item;
                    (decided ??= new(ReFS.PathComparer)).Add(name);
                }
                foreach (string stored in revision.Removed)
                {
                    string name = ReFS.CheckedRelative(stored);
                    folded.Add(name);
                    if (states.ContainsKey(name)) continue;
                    states[name] = null;
                }
            }
        }
        Fold(delta.From, fromStates);
        Fold(delta.To, toStates);

        // Every folded name that one end left undecided needs its state at the common ancestor. One pass per
        // ancestor manifest resolves all of them and stops as soon as they are known, so no ancestor index,
        // child table or manifest hash is built.
        var commonStates = new Dictionary<string, Item?>(ReFS.PathComparer);
        var pending = new HashSet<string>(ReFS.PathComparer);
        foreach (string name in folded)
            if (!fromStates.ContainsKey(name) || !toStates.ContainsKey(name)) pending.Add(name);
        for (var ancestor = delta.Common; pending.Count != 0;)
        {
            ct.ThrowIfCancellationRequested();
            List<string>? decided = null;
            foreach (var item in ancestor.Updates)
            {
                if (!pending.Contains(item.Path)) continue;
                ValidateItem(item);
                commonStates[item.Path] = item;
                (decided ??= []).Add(item.Path);
            }
            if (decided != null) foreach (string name in decided) pending.Remove(name);
            foreach (string stored in ancestor.Removed)
            {
                string name = ReFS.CheckedRelative(stored);
                if (pending.Remove(name)) commonStates[name] = null;
            }
            if (pending.Count == 0) break;
            if (ancestor.StorageParent is null)
            {
                // The common ancestor is an uncut root that does not hold the remaining names.
                foreach (string name in pending) commonStates[name] = null;
                break;
            }
            ancestor = walk.Parent(ancestor);
        }

        var changes = new List<TreeChange>();
        foreach (string name in folded)
        {
            ct.ThrowIfCancellationRequested();
            TreeEntry? before = (fromStates.TryGetValue(name, out var beforeState) ? beforeState : commonStates.GetValueOrDefault(name))?.Entry;
            TreeEntry? after = (toStates.TryGetValue(name, out var afterState) ? afterState : commonStates.GetValueOrDefault(name))?.Entry;
            // The snapshot-only rule of TreeManifest.Compare. The store policy hands snapshot-only down the
            // namespace, so a hidden directory hides no visible descendant that this filter would report.
            if (!options.IncludeSnapshotOnly && (before?.SnapshotOnly == true || after?.SnapshotOnly == true)) continue;
            // File identity is volume specific and excluded from the comparison, like every stored diff.
            // A folded name can be absent on both ends, for instance a path created and deleted again
            // inside one chain; that is the one case the complete comparison never sees as a change.
            if (before is null && after is null) continue;
            if (before is null || after is null || before with { FileId = null } != after with { FileId = null })
                changes.Add(new(before?.RelativePath ?? after!.RelativePath, before, after));
        }
        changes.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new GenerationDeltaResult
        {
            From = from, To = to, Changes = changes.AsReadOnly(), Mode = GenerationDeltaMode.Delta,
            Fallback = GenerationDeltaFallback.None, CommonAncestor = delta.Common.Id,
            FromGenerations = delta.From.Count, ToGenerations = delta.To.Count, FoldedPaths = folded.Count
        };
    }
}
