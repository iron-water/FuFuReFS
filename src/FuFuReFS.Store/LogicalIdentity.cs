namespace FuFuReFS.Store;

/// <summary>One first-parent version of a logical name. Physical file IDs and content owners may change.</summary>
public sealed record IdentityVersion(GenerationId Generation, Guid LogicalId, TreeEntry Entry);

public sealed partial class SnapshotStore
{
    /// <summary>Identity survives edits, moves and storage compaction, not copies. Older v2 entries use
    /// a path-derived seed until touched by an identity-aware writer; old renames cannot be inferred.</summary>
    public Guid? GetLogicalId(GenerationId generation, string path, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        return ReadSnapshot(generation, ct).Items.Get(ReFS.CheckedRelative(path))?.Identity;
    }

    /// <summary>Walk first parents through explicit renames. Stops at creation or truncated history.</summary>
    public IReadOnlyList<IdentityVersion> TraceIdentity(GenerationId generation, string path, int limit = 100,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var access = Enter(ct);
        var result = new List<IdentityVersion>();
        var seen = new HashSet<GenerationId>();
        var name = ReFS.CheckedRelative(path);
        Guid? identity = null;
        while (result.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(generation)) throw new InvalidDataException("Cycle in logical history.");
            var view = ReadSnapshot(generation, ct);
            var item = view.Items.Get(name);
            if (identity != null && item?.Identity != identity)
                item = view.Items.Values.SingleOrDefault(i => i.Identity == identity);
            if (item == null) break;
            identity = item.Identity;
            name = item.Path;
            result.Add(new(generation, identity.Value, item.Entry));
            if (view.Parents.Length == 0) break;
            generation = view.Parents[0];
        }
        return result.AsReadOnly();
    }

    // These three indexes are private to the merge, not cached snapshots. Normalize their namespaces
    // together, retaining the physical source paths. Never infer a move from a matching content hash.
    private MergePlan PlanNames(DirectoryIndex original, DirectoryIndex ours, DirectoryIndex theirs,
        MergeRules rules, CancellationToken ct)
    {
        MergePlan Standard() => MergePlanner.Plan(Tracked(original), Tracked(ours), Tracked(theirs), rules);
        var basis = ByIdentity(original);
        var left = ByIdentity(ours);
        var right = ByIdentity(theirs);
        var moves = new Dictionary<string, string>(ReFS.PathComparer);
        var conflicts = new Dictionary<string, string>(ReFS.PathComparer);
        var disputed = new Dictionary<string, string>(ReFS.PathComparer);
        foreach (var (id, old) in basis)
        {
            ct.ThrowIfCancellationRequested();
            var a = left.GetValueOrDefault(id);
            var b = right.GetValueOrDefault(id);
            bool movedA = a != null && a.Path != old.Path, movedB = b != null && b.Path != old.Path;
            if (!movedA && !movedB) continue;
            if (a == null || b == null || a.Entry.Kind != old.Entry.Kind || b.Entry.Kind != old.Entry.Kind ||
                movedA && movedB && a.Path != b.Path)
            {
                // Resolve each *actual* destination separately. The old name may no longer exist on
                // either side. Choosing both aliases must never publish the same logical ID twice.
                if (Occupied(ours, old.Path, id) || Occupied(theirs, old.Path, id) ||
                    new[] { a, b }.Any(item => item != null && (item.Entry.Kind != old.Entry.Kind ||
                        Occupied(original, item.Path, id) || Occupied(ours, item.Path, id) || Occupied(theirs, item.Path, id))))
                    conflicts[old.Path] = "A move collides with another logical identity.";
                else
                {
                    if (a != null) disputed[a.Path] = old.Path;
                    if (b != null) disputed[b.Path] = old.Path;
                }
                continue;
            }
            string target = movedA ? a.Path : b.Path;
            if (Occupied(ours, old.Path, id) || Occupied(theirs, old.Path, id) ||
                Occupied(original, target, id) || Occupied(ours, target, id) || Occupied(theirs, target, id))
            {
                conflicts[old.Path] = "A move collides with another logical identity.";
                continue;
            }
            moves.Add(old.Path, target);
        }
        if (conflicts.Count != 0) return Reject();
        if (moves.Count == 0) return MarkDisputed(Standard());

        // Additions inside a directory moved by the *other* side follow that directory. Reject
        // policy crossings, links, swaps and alias collisions instead of overwriting another entry.
        var prepared = new List<(DirectoryIndex Index, List<(string Old, Item New)> Moves)>();
        foreach (var tree in new[] { original, ours, theirs })
        {
            var changes = new List<(string, Item)>();
            var targets = new HashSet<string>(ReFS.PathComparer);
            foreach (var item in tree.Items.Values)
            {
                ct.ThrowIfCancellationRequested();
                string? target = null;
                for (string? p = item.Path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                {
                    if (!moves.TryGetValue(p, out var destination)) continue;
                    target = destination + item.Path[p.Length..];
                    break;
                }
                if (target == null || target == item.Path) continue;
                if (item.Policy != EntryPolicy.Track || PolicyOf(target) != EntryPolicy.Track ||
                    item.Entry.Kind is not (EntryKind.File or EntryKind.Directory) || !targets.Add(target) ||
                    Occupied(tree, target, item.Identity))
                {
                    conflicts[item.Path] = "Move crosses a policy, link or occupied path.";
                    continue;
                }
                changes.Add((item.Path, item with
                {
                    Entry = item.Entry with { RelativePath = target, FileId = null }, LogicalId = item.Identity,
                    OwnerPath = item.Owner == null || target == item.SourcePath ? null : item.SourcePath
                }));
            }
            prepared.Add((tree, changes));
        }
        if (conflicts.Count != 0) return Reject();
        foreach (var (tree, changes) in prepared)
        {
            foreach (var (old, _) in changes) tree.Set(old, null);
            foreach (var (_, item) in changes) tree.Set(item.Path, item);
        }
        // One side can move beneath a newly created parent which does not exist in the other two
        // trees. Plan over the union, not by fabricating that parent on either side.
        var origins = moves.ToDictionary(x => x.Value, x => x.Key, ReFS.PathComparer);
        var plan = MergePlanner.PlanEntries(original.Items.Values, ours.Items.Values, theirs.Items.Values, rules);
        return MarkDisputed(new MergePlan(Array.AsReadOnly(plan.Entries.Select(e => origins.TryGetValue(e.RelativePath, out var from)
            ? e with { OriginalPath = from } : e).ToArray())));

        MergePlan MarkDisputed(MergePlan planned)
        {
            if (disputed.Count == 0) return planned;
            var result = planned.Entries.ToArray();
            var kept = new Dictionary<string, int>(ReFS.PathComparer);
            for (int i = 0; i < result.Length; i++)
            {
                var entry = result[i];
                if (!disputed.TryGetValue(entry.RelativePath, out var origin)) continue;
                result[i] = entry with { OriginalPath = origin };
                if (rules.Decision(entry.RelativePath) == null)
                    result[i] = result[i] with { Strategy = MergeStrategy.Conflict, Detail = "Move versus deletion or divergent move from " + origin };
                else if (entry.ResultKind != null && !kept.TryAdd(origin, i))
                {
                    const string duplicate = "Both destinations would retain the same logical identity.";
                    int prior = kept[origin];
                    result[prior] = result[prior] with { Strategy = MergeStrategy.Conflict, Detail = duplicate };
                    result[i] = result[i] with { Strategy = MergeStrategy.Conflict, Detail = duplicate };
                }
            }
            return new(Array.AsReadOnly(result));
        }

        static bool Occupied(DirectoryIndex tree, string path, Guid id) =>
            tree.Items.TryGetValue(path, out var other) && other.Identity != id;
        Dictionary<Guid, Item> ByIdentity(DirectoryIndex tree)
        {
            var map = new Dictionary<Guid, Item>(tree.Items.Count);
            foreach (var i in tree.Items.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (i.Policy == EntryPolicy.Track && !map.TryAdd(i.Identity, i))
                    throw new InvalidDataException("Ambiguous logical identity: " + i.Path);
            }
            return map;
        }
        MergePlan Reject()
        {
            var entries = Standard().Entries.ToArray();
            bool marked = false;
            for (int i = 0; i < entries.Length; i++)
                if (conflicts.TryGetValue(entries[i].RelativePath, out var reason))
                {
                    entries[i] = entries[i] with { Strategy = MergeStrategy.Conflict, Detail = reason };
                    marked = true;
                }
            if (!marked) throw new InvalidDataException("Untracked move collision.");
            return new(Array.AsReadOnly(entries));
        }
    }
}
