using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private static TreeManifest Tracked(DirectoryIndex tree) => new(tree.Items.Values.Where(i => i.Policy == EntryPolicy.Track)
        .Select(i => i.Entry).ToArray(), true);
    public MergePlan PlanMerge(GenerationId baseline, GenerationId ours, GenerationId theirs, MergeRules rules)
    {
        using var access = Enter();
        return MergePlanner.Plan(Tracked(Load(baseline)), Tracked(Load(ours)), Tracked(Load(theirs)), rules);
    }

    /// <summary>Publishes the latest completed checkpoint. A stale expectation always fails, even with merge rules.</summary>
    public PublishResult Publish(Workspace ws, string branch, GenerationId expected, MergeRules? merge = null, CancellationToken ct = default)
    {
        if (!ReferenceEquals(ws.Store, this)) throw new ArgumentException("Foreign workspace.", nameof(ws));
        lock (ws.Gate)
        {
            ws.CheckOpen();
            using var access = Enter(ct);
            var observed = Head(branch);
            if (observed != expected) return new(false, observed);
            var candidate = ws.Current;
            MergePlan? plan = null;
            if (ws.Base != observed && merge != null)
            {
                var original = Load(ws.Base);
                var ours = Load(ws.Current);
                var theirs = Load(observed);
                plan = MergePlanner.Plan(Tracked(original), Tracked(ours), Tracked(theirs), merge);
                if (plan.HasConflicts) return new(false, observed, plan);
                var merged = new DirectoryIndex();
                var generated = new Dictionary<string, byte[]>(ReFS.PathComparer);
                var id = GenerationId.New();
                foreach (var e in plan.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = e.RelativePath;
                    if (e.Strategy == MergeStrategy.Regenerate) continue; // The caller consumes the plan and rebuilds these outputs.
                    if (e.Strategy == MergeStrategy.ContentMerge)
                    {
                        byte[]? Content(DirectoryIndex tree)
                        {
                            if (!tree.Items.TryGetValue(path, out var item)) return null;
                            string src = Source(item);
                            ReFS.NoLinks(src);
                            return File.ReadAllBytes(src);
                        }
                        var data = merge.MergeContent(new(path, Content(original), Content(ours), Content(theirs))).Content;
                        if (data == null) continue;
                        generated.Add(path, data);
                        var template = ours.Items[path];
                        var entry = template.Entry with { FileId = null, Length = data.LongLength, LastWriteUtcTicks = DateTime.UtcNow.Ticks,
                            Sha256 = Convert.ToHexString(SHA256.HashData(data)) };
                        merged.Set(path, template with { Entry = entry, Owner = id });
                    }
                    else merged.Set(path, (e.Strategy == MergeStrategy.Ours ? ours : theirs).Items.GetValueOrDefault(path));
                }
                foreach (var item in ours.Items.Values.Where(i => i.Policy == EntryPolicy.SnapshotOnly).OrderBy(i => i.Path.Length))
                {
                    var parent = Path.GetDirectoryName(item.Path)!;
                    if ((parent.Length == 0 || merged.Items.GetValueOrDefault(parent)?.Entry.Kind == EntryKind.Directory) &&
                        merge.Match(item.Path) != MergeStrategy.Regenerate && !merged.Items.ContainsKey(item.Path))
                        merged.Set(item.Path, item);
                }
                if (merged.FileCount > Options.MaxFiles || merged.Bytes > Options.MaxLogicalBytes)
                    throw new NotSupportedException("Merged tree exceeds configured store limits.");
                _ = merged.Tree();
                var r = new Revision(id, null, 0, null, null, Options.PolicyVersion, merged.Items.Values.OrderBy(i => i.Path, StringComparer.Ordinal).ToArray(), []);
                Save(r, (item, dest) => File.WriteAllBytes(dest, generated[item.Path]), ct);
                candidate = id;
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
            using var access = Enter(ct);
            var original = Load(ws.Base);
            var theirs = Load(newer);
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
            var refreshed = ws.Capture(ct);
            if (conflicts.Length == 0) ws.Advance(refreshed.Report.Id, newer);
            return new(undo.Report.Id, refreshed.Report.Id, changed, conflicts);
        }
    }
}
