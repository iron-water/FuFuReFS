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

    private sealed record Delta(GenerationId Id, Guid? RootId, UsnCursor? Cursor, List<Item> Updates,
        HashSet<string> Removed, bool Incremental, int Records, bool Overflow, string? Reason,
        int HashedFiles, int ReusedHashes, int ScannedDirectories);

    // Find the stable enumeration frontier before walking any path. A moved directory and all its old
    // descendants are handled by their nearest stable parent, even if a child also has a data record.
    private sealed class Frontier
    {
        internal readonly HashSet<string> Rescan = new(ReFS.PathComparer);
        internal readonly HashSet<string> DirtyFiles = new(ReFS.PathComparer);
        internal readonly HashSet<Guid> DirtyIds = [];
        internal readonly HashSet<Guid> Moved = [];
        private readonly HashSet<string> unstable = new(ReFS.PathComparer);

        private bool BelowMove(string? path)
        {
            for (; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                if (unstable.Contains(path)) return true;
            return false;
        }

        internal int Read(string root, Guid rootId, DirectoryIndex index, ChangeJournal journal, UsnCursor since, CancellationToken ct)
        {
            int records = journal.Read(since, (c, _) =>
            {
                string? parent = c.ParentId == rootId ? "" : index.Names.GetValueOrDefault(c.ParentId);
                string? prior = index.Names.GetValueOrDefault(c.FileId);
                if (prior == null && parent == null && c.FileId != rootId) return;
                bool structural = (c.Reason & ChangeJournal.NamespaceChange) != 0;
                if ((c.Reason & (0x10000 | 0x100000)) != 0 || (structural && c.FileId == rootId))
                    throw new InvalidDataException("Root, reparse or hard-link topology changed.");
                if (c.FileId == rootId) return;
                bool directory = c.Attributes.HasFlag(FileAttributes.Directory) || prior != null && index.Items[prior].Entry.Kind == EntryKind.Directory;
                if (directory && structural)
                {
                    Moved.Add(c.FileId);
                    if (prior != null) unstable.Add(prior);
                }
                if (!directory) DirtyIds.Add(c.FileId);
                var previous = prior == null ? null : Path.GetDirectoryName(prior);
                if (structural || directory || prior == null || !ReFS.PathComparer.Equals(parent, previous))
                {
                    if (parent != null) Rescan.Add(parent);
                    if (previous != null) Rescan.Add(previous);
                }
                else DirtyFiles.Add(prior);
            }, ct);
            Rescan.RemoveWhere(BelowMove);
            DirtyFiles.RemoveWhere(p => BelowMove(p) || Rescan.Contains(Path.GetDirectoryName(p)!));
            var check = new HashSet<string>(Rescan, ReFS.PathComparer);
            foreach (var file in DirtyFiles) check.Add(Path.GetDirectoryName(file)!);
            foreach (var p in check)
            {
                var path = Path.Combine(root, p);
                ReFS.NoLinks(path);
                if (Identity(path) != (p.Length == 0 ? rootId : index.Items[p].Entry.FileId))
                    throw new InvalidDataException("Directory identity changed outside the journal frontier.");
            }
            return records;
        }
    }

    private Delta Scan(string root, Revision? previous, DirectoryIndex index, CancellationToken ct, string? forceScan = null)
    {
        ct.ThrowIfCancellationRequested();
        ReFS.NoLinks(root);
        var rootId = Identity(root);
        bool overflow = false, incremental = false;
        int records = 0, hashed = 0, reused = 0, scanned = 0;
        string? reason = forceScan;
        var frontier = new Frontier();
        UsnCursor? next = null;
        try
        {
            using var journal = new ChangeJournal(ReFS.Probe(root), Options.UseJournalNames);
            next = journal.Cursor;
            if (reason == null && rootId.HasValue && previous?.RootId == rootId && previous?.Cursor is { } since && !index.Ambiguous)
            {
                records = frontier.Read(root, rootId.Value, index, journal, since, ct);
                incremental = true;
                if (previous.PolicyVersion != Options.PolicyVersion) reason = "Path policy changed.";
            }
            else reason ??= "Initial scan, changed root or ambiguous identity.";
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            reason = e.Message;
            overflow = e is JournalGapException;
        }
        bool trust = incremental || Options.TrustMetadataOnRescan && !index.Ambiguous && rootId.HasValue && previous?.RootId == rootId;
        incremental &= reason == null;
        var id = GenerationId.New();
        var updates = new List<Item>();
        var missing = new HashSet<string>(ReFS.PathComparer);
        var stack = new Stack<(string Path, bool Recursive)>();
        var removedDirectories = new Stack<string>();
        if (!incremental) stack.Push(("", true));
        else
        {
            foreach (var directory in frontier.Rescan) stack.Push((directory, false));
            foreach (var path in frontier.DirtyFiles)
            {
                var old = index.Items[path];
                var full = Path.Combine(root, path);
                var info = new FileInfo(full);
                if (old.Entry.Kind != EntryKind.File || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    Identity(full) != old.Entry.FileId) return Scan(root, previous, index, ct, "Entry identity changed.");
                Record(path, new(info.Name, info.Attributes, old.Entry.FileId, info.Length, info.LastWriteTimeUtc.Ticks), old.Policy, old);
            }
        }
        while (stack.TryPop(out var visit))
        {
            ct.ThrowIfCancellationRequested();
            var directory = visit.Path;
            string full = Path.Combine(root, directory);
            ReFS.NoLinks(full);
            scanned++;
            if (index.Children.TryGetValue(directory, out var children)) missing.UnionWith(children);
            DirectoryIdentities.Visit(full, info =>
            {
                string relative = Path.Combine(directory, info.Name);
                var policy = PolicyOf(relative);
                if (policy == EntryPolicy.Exclude) return;
                index.Items.TryGetValue(relative, out var old);
                missing.Remove(relative);
                if (info.Directory)
                {
                    if (visit.Recursive || old?.Entry.Kind != EntryKind.Directory || old.Path != relative || old.Entry.FileId != info.Id ||
                        info.Id is Guid moved && frontier.Moved.Contains(moved)) stack.Push((relative, true));
                }
                else if (old?.Entry.Kind == EntryKind.Directory) removedDirectories.Push(old.Path);
                Record(relative, info, policy, old);
            }, ct);
            if (children != null)
                foreach (var child in children)
                    if (missing.Contains(child) && index.Items[child].Entry.Kind == EntryKind.Directory) removedDirectories.Push(child);
        }
        while (removedDirectories.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            if (!index.Children.TryGetValue(dir, out var children)) continue;
            foreach (var child in children)
                if (missing.Add(child) && index.Items[child].Entry.Kind == EntryKind.Directory) removedDirectories.Push(child);
        }
        return new(id, rootId, next, updates, missing, incremental, records, overflow, reason, hashed, reused, scanned);

        void Record(string path, DirectoryIdentities.Entry info, EntryPolicy policy, Item? old)
        {
            var full = Path.Combine(root, path);
            bool snapshot = policy == EntryPolicy.SnapshotOnly;
            Item item;
            if (info.Directory || info.Link)
            {
                var entry = info.Link ? ReFS.CaptureLink(root, path, info.Attributes.HasFlag(FileAttributes.Directory), info.Id) :
                    new TreeEntry(path, EntryKind.Directory, FileId: info.Id);
                item = new(entry with { SnapshotOnly = snapshot }, null, info.Attributes, policy);
            }
            else
            {
                Item? prior = old;
                if (!index.Ambiguous && info.Id is Guid identity && index.Names.TryGetValue(identity, out var source)) prior = index.Items[source];
                bool reuse = trust && info.Id is Guid file && !frontier.DirtyIds.Contains(file) && prior?.Entry.Kind == EntryKind.File &&
                    prior.Entry.FileId == file && prior.Entry.Length == info.Length && prior.Entry.LastWriteUtcTicks == info.UtcTicks;
                string hash = reuse ? prior!.Entry.Sha256! : ReFS.HashFile(full, ct);
                if (reuse) reused++; else hashed++;
                if (prior?.Entry.Sha256 != hash) prior = old?.Entry.Sha256 == hash ? old : null;
                var entry = new TreeEntry(path, EntryKind.File, info.Length, info.UtcTicks, info.Id, hash,
                    Mode: OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(full)) { SnapshotOnly = snapshot };
                item = new(entry, prior?.Owner ?? id, info.Attributes, policy) { OwnerPath = prior?.SourcePath == path ? null : prior?.SourcePath };
            }
            if (old != item) updates.Add(item);
        }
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

    internal CaptureResult Capture(string root, Revision? previous, DirectoryIndex? cache, CancellationToken ct,
        GenerationId? mergedParent = null)
    {
        var index = cache ?? new DirectoryIndex();
        var scan = Scan(root, previous, index, ct);
        var (id, rootId, next, updates, missing, incremental, records, _, reason, _, _, _) = scan;
        int changed = missing.Count + updates.Count(i => !i.Same(index.Items.GetValueOrDefault(i.Path)));
        // A current-only collection can compact the base of an already-open handle in another process.
        if (previous is { Depth: > 0 } && File.Exists(CutPath(previous.Id))) previous = ReadRevision(previous.Id);
        bool compact = previous == null || previous.Depth + 1 >= Options.CompactEvery;
        foreach (string p in missing) index.Set(p, null);
        foreach (var i in updates) index.Set(i.Path, null);
        foreach (var i in updates) index.Set(i.Path, i);
        if (index.FileCount > Options.MaxFiles || index.Bytes > Options.MaxLogicalBytes)
            throw new NotSupportedException($"Checkpoint exceeds configured limits ({index.FileCount} files, {index.Bytes} bytes).");
        var revision = new Revision(id, compact ? null : previous!.Id, compact ? 0 : previous!.Depth + 1,
            next, rootId, Options.PolicyVersion,
            (compact ? index.Items.Values.AsEnumerable() : updates).OrderBy(i => i.Path, StringComparer.Ordinal).ToArray(),
            compact ? [] : missing.Order(StringComparer.Ordinal).ToArray(),
            previous == null ? [] : mergedParent is { } other && other != previous.Id ? [previous.Id, other] : [previous.Id], DateTime.UtcNow);
        Save(revision, (item, dest) => ReFS.CloneFile(Path.Combine(root, item.Path), dest, FileOptions, ct), ct);
        return new(revision, index, new(id, changed, incremental, records, reason)
            { HashedFiles = scan.HashedFiles, ReusedHashes = scan.ReusedHashes, ScannedDirectories = scan.ScannedDirectories });
    }
}
