namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Compare states, not timestamps alone or storage owners. Compaction can change provenance without
    // changing the logical file. Do not turn an ancestor check into a lock on all its siblings.
    private bool PathsUnchanged(ReadState before, ReadState after, List<ChangeSet.Operation> operations, CancellationToken ct)
    {
        if (before.PolicyVersion != after.PolicyVersion || after.PolicyVersion != Options.PolicyVersion) return false;
        var paths = new HashSet<string>(ReFS.PathComparer);
        var trees = new HashSet<string>(ReFS.PathComparer);
        foreach (var operation in operations)
        {
            ct.ThrowIfCancellationRequested();
            Add(operation.Path);
            if (operation.Kind is ChangeSet.Kind.Copy or ChangeSet.Kind.Move) Add(operation.Target!);
        }
        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (!Equal(path)) return false;
        }
        if (trees.Count == 0) return true;
        // Scan both ways to detect newly created descendants as well as edits/removals. At most one
        // traversal per view regardless of the number of directory operations in the batch.
        foreach (var item in before.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (BelowTree(item.Path) && !Equal(item.Path)) return false;
        }
        foreach (var item in after.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (before.Items.Get(item.Path) == null && BelowTree(item.Path)) return false;
        }
        return true;

        void Add(string raw)
        {
            string path = ChangePath(raw);
            if (before.Items.Get(path)?.Entry.Kind == EntryKind.Directory) trees.Add(path);
            for (string? p = path; !string.IsNullOrEmpty(p) && paths.Add(p); p = Path.GetDirectoryName(p)) { }
        }
        bool Equal(string path)
        {
            var a = before.Items.Get(path);
            var b = after.Items.Get(path);
            if (a == null || b == null) return a == b;
            return a.Identity == b.Identity && a.Same(b) && (a.Entry.Kind != EntryKind.Directory || a.Entry.FileId == b.Entry.FileId);
        }
        bool BelowTree(string path)
        {
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (trees.Contains(parent)) return true;
            return false;
        }
    }

    /// <summary>Merge a source branch (theirs) into the expected destination (ours), without forking.
    /// Default fast-forwards preserve the entire source generation; divergent merges retain destination
    /// snapshot-only entries. Both observed tips must still be current at publication. Set expectedSource
    /// when only a particular reviewed generation of the source is authorized for publication.</summary>
    public PublishResult MergeBranches(string source, string destination, GenerationId expectedHead,
        MergeRules? rules = null, CancellationToken ct = default, GenerationId? expectedSource = null)
    {
        using var access = Enter(ct);
        var observed = Head(destination);
        if (observed != expectedHead) return new(false, observed);
        var incoming = Head(source);
        if (expectedSource.HasValue && expectedSource.Value != incoming) return new(false, observed);
        EnsureAvailable(incoming);
        EnsureAvailable(observed);
        var right = ReadSnapshot(incoming, ct);
        var left = incoming == observed ? right : ReadSnapshot(observed, ct);
        if (left.PolicyVersion != Options.PolicyVersion || right.PolicyVersion != Options.PolicyVersion)
            throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        // Direct parentage is a proof of ancestry even after history truncation. No directory index,
        // DAG walk or materialization on a one-commit fast-forward.
        var baseline = incoming == observed || right.Parents.Contains(observed) ? observed :
            left.Parents.Contains(incoming) ? incoming : MergeBase(observed, incoming, ct);
        var candidate = observed;
        MergePlan? plan = null;
        if (baseline != incoming)
        {
            if (baseline == observed && (rules == null || rules.Count == 0))
            {
                if (right.FileCount > Options.MaxFiles || right.Bytes > Options.MaxLogicalBytes)
                    throw new NotSupportedException("Merged tree exceeds configured store limits.");
                candidate = incoming;
            }
            else
            {
                rules ??= new();
                var ours = LoadAvailable(observed);
                var theirs = LoadAvailable(incoming);
                var original = baseline == observed ? ours : Load(baseline);
                plan = Plan(baseline, original, ours, theirs, rules, ct);
                if (plan.HasConflicts) return new(false, observed, plan);
                candidate = GenerationId.New();
                var rejected = BuildMerge(candidate, observed, incoming, plan, rules, original, ours, theirs, ct);
                if (rejected != null) return new(false, observed, rejected);
            }
        }
        // The content callback may itself commit. Take both locks only after all expensive work, in
        // deterministic key order, and never lock the same branch twice.
        int order = string.CompareOrdinal(BranchKey(source), BranchKey(destination));
        using var first = LockBranch(order < 0 ? source : destination, ct);
        using var second = order == 0 ? null : LockBranch(order < 0 ? destination : source, ct);
        observed = Head(destination);
        if (observed != expectedHead || !TryHead(source, out var now) || incoming != now) return new(false, observed, plan);
        ct.ThrowIfCancellationRequested();
        if (candidate != observed) Write(HeadPath(destination), new Pointer(destination, candidate));
        return new(true, candidate, plan);
    }
}
