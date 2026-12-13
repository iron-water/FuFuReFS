namespace FuFuReFS.Store;

internal sealed record CaptureResult(Revision Revision, DirectoryIndex Index, Checkpoint Report);

public sealed partial class SnapshotStore
{
    internal EntryPolicy PolicyOf(string path)
    {
        if (Options.Policy == null) return EntryPolicy.Track;
        EntryPolicy result = EntryPolicy.Track;
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            var policy = Options.Policy(current);
            if (!Enum.IsDefined(policy)) throw new InvalidDataException("Unknown path policy.");
            if (policy == EntryPolicy.Exclude) return policy;
            if (policy == EntryPolicy.SnapshotOnly) result = policy;
        }
        return result;
    }

    private static HashSet<string> ChangedDirectories(string root, Guid rootId, DirectoryIndex index, ChangeJournal journal,
        UsnCursor since, HashSet<string> rescan, HashSet<string> dirtyFiles, out int records, CancellationToken ct)
    {
        var parents = new HashSet<string>(ReFS.PathComparer);
        records = journal.Read(since, (c, _) =>
        {
            string? parent = c.ParentId == rootId ? "" : index.Names.GetValueOrDefault(c.ParentId);
            string? name = index.Names.GetValueOrDefault(c.FileId);
            if (name == null && parent == null && c.FileId != rootId) return;
            if ((c.Reason & (0x10000 | 0x100000)) != 0 ||
                (c.Reason & ChangeJournal.NamespaceChange) != 0 && (c.Attributes.HasFlag(FileAttributes.Directory) ||
                 c.FileId == rootId || name != null && index.Items[name].Entry.Kind == EntryKind.Directory))
                throw new InvalidDataException("Directory, reparse or hard-link topology changed.");
            bool structural = (c.Reason & ChangeJournal.NamespaceChange) != 0;
            if (parent != null)
            {
                parents.Add(parent);
                if (structural || name == null || !ReFS.PathComparer.Equals(parent, Path.GetDirectoryName(name))) rescan.Add(parent);
            }
            if (name != null)
            {
                var previous = Path.GetDirectoryName(name)!;
                parents.Add(previous);
                if (structural || parent == null) rescan.Add(previous);
                else dirtyFiles.Add(name);
            }
        }, ct);
        foreach (var p in parents)
        {
            string path = Path.Combine(root, p);
            ReFS.NoLinks(path);
            if (Identity(path) != (p.Length == 0 ? rootId : index.Items[p].Entry.FileId))
                throw new InvalidDataException("Directory identity changed.");
        }
        return parents;
    }

    private Item Describe(string root, string name, DirectoryIdentities.Entry info, EntryPolicy policy, CancellationToken ct)
    {
        var path = Path.Combine(root, name);
        var entry = info.Link ? ReFS.CaptureLink(root, name, info.Attributes.HasFlag(FileAttributes.Directory), info.Id) :
            info.Directory ? new TreeEntry(name, EntryKind.Directory, FileId: info.Id) :
            new TreeEntry(name, EntryKind.File, info.Length, info.UtcTicks, info.Id, ReFS.HashFile(path, ct),
                Mode: OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(path));
        return new(entry with { SnapshotOnly = policy == EntryPolicy.SnapshotOnly }, null, info.Attributes, policy);
    }

    // Sampling before enumeration means records created while saving are replayed, never skipped.
    // The caller must quiesce writers at checkpoint boundaries, including externally linked writers.
    private sealed record Delta(GenerationId Id, Guid? RootId, UsnCursor? Cursor, List<Item> Updates,
        HashSet<string> Removed, bool Incremental, int Records, bool Overflow, string? Reason);

    private Delta Scan(string root, Revision? previous, DirectoryIndex index, CancellationToken ct, string? forceScan = null)
    {
        ct.ThrowIfCancellationRequested();
        ReFS.NoLinks(root);
        var rootId = Identity(root);
        bool overflow = false;
        int records = 0;
        string? reason = null;
        HashSet<string>? parents = null;
        var rescan = new HashSet<string>(ReFS.PathComparer);
        var dirtyFiles = new HashSet<string>(ReFS.PathComparer);
        UsnCursor? next = null;
        try
        {
            using var journal = new ChangeJournal(ReFS.Probe(root), Options.UseJournalNames);
            next = journal.Cursor;
            if (forceScan != null) reason = forceScan;
            else if (rootId.HasValue && previous?.RootId == rootId && previous?.Cursor is { } since && !index.Ambiguous &&
                previous.PolicyVersion == Options.PolicyVersion)
                parents = ChangedDirectories(root, rootId.Value, index, journal, since, rescan, dirtyFiles, out records, ct);
            else reason = "Initial scan, changed policy/root or ambiguous identity.";
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            reason = e.Message;
            overflow = e is JournalGapException;
        }
        var id = GenerationId.New();
        var updates = new List<Item>();
        var missing = new HashSet<string>(ReFS.PathComparer);
        if (parents == null) missing.UnionWith(index.Items.Keys);
        else
        {
            foreach (var parent in rescan)
                if (index.Children.TryGetValue(parent, out var prior)) missing.UnionWith(prior);
            foreach (var path in dirtyFiles)
            {
                var old = index.Items[path];
                if (old.Entry.Kind == EntryKind.Directory || rescan.Contains(Path.GetDirectoryName(path)!)) continue;
                string full = Path.Combine(root, path);
                var info = new FileInfo(full);
                if (old.Entry.Kind != EntryKind.File || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    Identity(full) != old.Entry.FileId) return Scan(root, previous, index, ct, "Entry identity or directory topology changed.");
                var entry = new DirectoryIdentities.Entry(info.Name, info.Attributes, old.Entry.FileId, info.Length, info.LastWriteTimeUtc.Ticks);
                var item = Describe(root, path, entry, old.Policy, ct);
                item = item with { Owner = old.Entry.Sha256 == item.Entry.Sha256 ? old.Owner : id };
                if (item != old) updates.Add(item);
            }
        }
        var stack = new Stack<string>(parents == null ? new HashSet<string> { "" } : rescan);
        while (stack.TryPop(out string? directory))
        {
            DirectoryIdentities.Visit(Path.Combine(root, directory), info =>
            {
                string relative = Path.Combine(directory, info.Name);
                var policy = PolicyOf(relative);
                if (policy == EntryPolicy.Exclude) return;
                index.Items.TryGetValue(relative, out var old);
                if (info.Directory && (parents == null || old?.Entry.Kind != EntryKind.Directory)) stack.Push(relative);
                missing.Remove(relative);
                var item = Describe(root, relative, info, policy, ct);
                if (item.Entry.Kind == EntryKind.File)
                {
                    bool reuse = old != null && old.Entry.Sha256 == item.Entry.Sha256 && old.Path == relative;
                    item = item with { Owner = reuse ? old!.Owner : id };
                }
                if (old != item) updates.Add(item);
            }, ct);
        }
        // Changes to aliases or a directory entry require rebuilding all descendant paths.
        if (parents != null && (missing.Any(p => index.Items[p].Entry.Kind == EntryKind.Directory) ||
            updates.Any(i => index.Items.TryGetValue(i.Path, out var before) && before.Entry.Kind == EntryKind.Directory && i.Entry.Kind != EntryKind.Directory)))
            return Scan(root, previous, index, ct, "Entry identity or directory topology changed.");
        return new(id, rootId, next, updates, missing, parents != null, records, overflow, reason);
    }

    internal WorkspaceChanges Inspect(string root, Revision previous, DirectoryIndex index, CancellationToken ct)
    {
        var d = Scan(root, previous, index, ct);
        var changes = d.Removed.Select(path => new TreeChange(path, index.Items[path].Entry, null))
            .Concat(d.Updates.Where(i => !i.Same(index.Items.GetValueOrDefault(i.Path)))
                .Select(i => new TreeChange(i.Path, index.Items.GetValueOrDefault(i.Path)?.Entry, i.Entry)))
            .OrderBy(c => c.RelativePath, StringComparer.Ordinal).ToArray();
        return new(previous.Id, changes, d.Incremental, d.Records, d.Overflow, d.Reason);
    }

    internal CaptureResult Capture(string root, Revision? previous, DirectoryIndex? cache, CancellationToken ct)
    {
        var index = cache ?? new DirectoryIndex();
        var (id, rootId, next, updates, missing, incremental, records, _, reason) = Scan(root, previous, index, ct);
        int changed = missing.Count + updates.Count(i => !i.Same(index.Items.GetValueOrDefault(i.Path)));
        bool compact = previous == null || previous.Depth + 1 >= Options.CompactEvery;
        foreach (string p in missing) index.Set(p, null);
        foreach (var i in updates) index.Set(i.Path, null);
        foreach (var i in updates) index.Set(i.Path, i);
        if (index.FileCount > Options.MaxFiles || index.Bytes > Options.MaxLogicalBytes)
            throw new NotSupportedException($"Checkpoint exceeds configured limits ({index.FileCount} files, {index.Bytes} bytes).");
        var revision = new Revision(id, compact ? null : previous!.Id, compact ? 0 : previous!.Depth + 1,
            next, rootId, Options.PolicyVersion,
            (compact ? index.Items.Values.AsEnumerable() : updates).OrderBy(i => i.Path, StringComparer.Ordinal).ToArray(),
            compact ? [] : missing.Order(StringComparer.Ordinal).ToArray());
        Save(revision, (item, dest) => ReFS.CloneFile(Path.Combine(root, item.Path), dest, FileOptions, ct), ct);
        return new(revision, index, new(id, changed, incremental, records, reason));
    }
}
