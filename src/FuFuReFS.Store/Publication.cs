namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private static TreeManifest Tracked(DirectoryIndex tree) => new(tree.Items.Values.Where(i => i.Policy == EntryPolicy.Track)
        .Select(i => i.Entry).ToArray(), true);
    public MergePlan PlanMerge(GenerationId baseline, GenerationId ours, GenerationId theirs, MergeRules rules)
    {
        using var access = Enter();
        return Plan(baseline, Load(baseline), LoadAvailable(ours), LoadAvailable(theirs), rules);
    }

    public MergePlan PlanMerge(GenerationId ours, GenerationId theirs, MergeRules rules)
    {
        using var access = Enter();
        var baseline = MergeBase(ours, theirs, default);
        return Plan(baseline, Load(baseline), LoadAvailable(ours), LoadAvailable(theirs), rules);
    }

    private MergePlan Plan(GenerationId baseline, DirectoryIndex original, DirectoryIndex ours, DirectoryIndex theirs, MergeRules rules, CancellationToken ct = default)
    {
        var plan = MergePlanner.Plan(Tracked(original), Tracked(ours), Tracked(theirs), rules);
        return GuardMerge(plan, rules, original, ours, theirs, File.Exists(ExpiredPath(baseline)), ct);
    }

    /// <summary>Publishes the latest completed checkpoint. A stale expectation always fails, even with merge rules.</summary>
    /// <remarks>Planning, content callbacks and candidate creation run outside the branch lock. A competing writer
    /// may win the final head check. Retry against the new head. The unreferenced candidate is swept by the next GC.
    /// The shared store lock spans this work, so exclusive garbage collection and backup planning wait.</remarks>
    public PublishResult Publish(Workspace ws, string branch, GenerationId expected, MergeRules? merge = null, CancellationToken ct = default)
    {
        if (!ReferenceEquals(ws.Store, this)) throw new ArgumentException("Foreign workspace.", nameof(ws));
        lock (ws.Gate)
        {
            ws.CheckOpen(ct);
            using var access = Enter(ct);
            var observed = Head(branch);
            if (observed != expected) return new(false, observed);
            var candidate = ws.Current;
            MergePlan? plan = null;
            if (ws.Base != observed && ws.Current != observed && merge != null)
            {
                var baseline = MergeBase(ws.Current, observed, ct);
                var original = Load(baseline);
                var ours = LoadAvailable(ws.Current);
                var theirs = LoadAvailable(observed);
                plan = Plan(baseline, original, ours, theirs, merge, ct);
                if (plan.HasConflicts) return new(false, observed, plan);
                candidate = GenerationId.New();
                var rejected = BuildMerge(candidate, ws.Current, observed, plan, merge, original, ours, theirs, ct);
                if (rejected != null) return new(false, observed, rejected);
            }
            // Never execute an external content merger or copy a tree while holding a branch lock.
            using var guard = LockBranch(branch, ct);
            observed = Head(branch);
            if (observed != expected) return new(false, observed, plan);
            ct.ThrowIfCancellationRequested();
            Write(HeadPath(branch), new Pointer(branch, candidate));
            // A merged tree may differ from the working files. Leave it for an explicit RefreshFrom or Restore.
            if (candidate == ws.Current)
            {
                // A successful pointer swap is final. Report a separate resume-record error without inviting a retry.
                try { ws.Advance(candidate, candidate); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { return new(true, candidate, plan) { WorkspaceUpdateError = e.Message }; }
            }
            return new(true, candidate, plan);
        }
    }

    internal RefreshReport Refresh(Workspace ws, GenerationId newer, CancellationToken ct)
    {
        lock (ws.Gate)
        {
            ws.CheckOpen(ct);
            using var access = Enter(ct);
            var original = Load(ws.Base);
            var theirs = LoadAvailable(newer);
            var undo = ws.Capture(ct);
            var mine = undo.Index;
            var plan = MergePlanner.Plan(original.Tree(), mine.Tree(), theirs.Tree(), new());
            var conflicts = plan.Entries.Where(e => e.Strategy == MergeStrategy.Conflict).Select(e => e.RelativePath).ToArray();
            var target = new DirectoryIndex();
            foreach (var i in mine.Items.Values) target.Set(i.Path, i);
            foreach (var entry in plan.Entries.Where(e => e.Strategy == MergeStrategy.Theirs))
            {
                string path = entry.RelativePath;
                // Keep ancestors of conflicted paths, as well as descendants of a conflicted ancestor.
                if (conflicts.Any(c => ReFS.Within(c, path) || ReFS.Within(path, c))) continue;
                target.Set(path, theirs.Items.GetValueOrDefault(path));
            }
            _ = target.Tree();
            PinInternal(undo.Report.Id);
            int changed = Apply(ws.Root, mine, target, ct);
            // Only a complete refresh incorporates the remote history. A partial refresh must keep conflicts pending.
            var refreshed = ws.Capture(ct, conflicts.Length == 0 ? newer : null);
            if (conflicts.Length == 0) ws.Advance(refreshed.Report.Id, newer);
            return new(undo.Report.Id, refreshed.Report.Id, changed, conflicts);
        }
    }
}
