using System.ComponentModel;

namespace FuFuReFS.Store;

/// <summary>How a watched workspace changed one relative path since the preceding poll.</summary>
public enum ConflictChangeKind
{
    Created,
    Modified,
    Deleted
}

/// <summary>One state transition that one watched workspace made to one relative path.</summary>
public sealed record ConflictingChange(string Workspace, string RelativePath, ConflictChangeKind Kind, Guid? FileId)
{
    /// <summary>The changed path is a directory.</summary>
    public bool Directory { get; init; }

    /// <summary>The change covers every path below <see cref="RelativePath"/> because the directory was removed or replaced.</summary>
    public bool Subtree { get; init; }

    /// <summary>True when a whole-tree comparison found the change because the journal was missing or could not describe it.</summary>
    public bool Rescanned { get; init; }
}

/// <summary>Two or more watched workspaces changed the same relative path, or overlapping subtrees, since the last resolution.</summary>
public sealed record PathConflict(string RelativePath, IReadOnlyList<ConflictingChange> Changes);

/// <summary>The watch stopped using the journal for one workspace, or resumed it after a fallback.</summary>
public sealed record WatchFallback(string Workspace, string Reason, bool Recovered);

/// <summary>The changes, conflicts and degradation notices produced by one poll.</summary>
public sealed record ConflictPoll(
    IReadOnlyList<ConflictingChange> Changes,
    IReadOnlyList<PathConflict> Conflicts,
    IReadOnlyList<WatchFallback> Fallbacks)
{
    /// <summary>At least one workspace only recorded its first full comparison, so later polls can report changes.</summary>
    public bool Baseline { get; init; }

    /// <summary>True when the poll reported a change or a conflict.</summary>
    public bool Any => Changes.Count > 0 || Conflicts.Count > 0;
}

/// <summary>Bounds and selection for <see cref="ConflictWatch"/>.</summary>
public sealed record ConflictWatchOptions
{
    /// <summary>Delay used by the asynchronous polling helpers. Explicit <see cref="ConflictWatch.Poll"/> never waits.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a workspace without a usable journal is compared against its previous tree.</summary>
    public TimeSpan RescanInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Ask the journal for names. This needs an elevated read-only volume handle and silently falls back.</summary>
    public bool UseJournalNames { get; init; }

    /// <summary>Returns true for a relative path that must not produce changes or conflicts.</summary>
    public Func<string, bool>? Ignore { get; init; }

    /// <summary>Bound of tracked entries per workspace. Exceeding it reports a fallback instead of partial results.</summary>
    public int MaxEntries { get; init; } = 1_000_000;

    /// <summary>Bound of journal records kept for all watchers of one volume before a subscriber must rescan.</summary>
    public int MaxBufferedRecords { get; init; } = 100_000;

    /// <summary>Bound of journal records one poll may consume before it rescans the whole tree.</summary>
    public int MaxRecordsPerPoll { get; init; } = 250_000;

    /// <summary>Bound of unresolved conflicts kept by <see cref="ConflictWatch.Pending"/>.</summary>
    public int MaxPending { get; init; } = 4096;
}

/// <summary>
/// Watches several working directories and warns when two of them change the same relative path, which is
/// what makes an independent branch publish conflict. Every root is indexed once by file identity. The volume
/// journal then supplies dirty paths; a reread of only the affected directory turns those records into precise
/// paths without opening or traversing links. One journal session per volume is shared by every watched root in
/// the process, so a poll reads each volume once no matter how many workspaces live on it.
/// <para>
/// A change is never assumed from a journal record alone: the file is stated or its directory is re-enumerated.
/// A missing, disabled, replaced or truncated journal, an unknown directory, a hard link with several names or a
/// record budget overflow all fall back to a full tree comparison against the previous index, so a degraded poll
/// reports more work instead of missing edits. Multiple records and multiple roots for the same path collapse
/// into one change and one conflict per poll. A conflict stays in <see cref="Pending"/> until
/// <see cref="Resolve"/> or <see cref="Clear"/>, and is only returned by <see cref="ConflictPoll.Conflicts"/> once.
/// </para>
/// <para>Members are not thread-safe. Use one poll at a time and dispose the watch to release volume handles.</para>
/// </summary>
public sealed class ConflictWatch : IDisposable
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly List<WatchedRoot> roots = [];
    private readonly Dictionary<string, WatchedRoot> byDirectory = new(ReFS.PathComparer);
    private readonly Dictionary<string, PathConflict> pending = new(ReFS.PathComparer);
    private readonly Queue<string> pendingOrder = new();
    private bool disposed;

    private ConflictWatch(ConflictWatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RescanInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxBufferedRecords, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxRecordsPerPoll, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPending, 1);
        Options = options;
    }

    /// <summary>Creates a watch without any workspace. Add roots before the first poll.</summary>
    public static ConflictWatch Open(ConflictWatchOptions? options = null) => new(options ?? new());

    public ConflictWatchOptions Options { get; }

    /// <summary>Names of the watched workspaces in registration order. A name defaults to the full root path.</summary>
    public IReadOnlyList<string> Workspaces => [.. roots.Select(root => root.Name)];

    /// <summary>Conflicts reported earlier and not yet resolved, ordered by relative path.</summary>
    public IReadOnlyList<PathConflict> Pending
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var list = pending.Values.ToList();
            list.Sort(static (x, y) => StringComparer.Ordinal.Compare(x.RelativePath, y.RelativePath));
            return list;
        }
    }

    /// <summary>Adds a workspace root. Adding the same directory again only updates the name.</summary>
    /// <exception cref="ArgumentException">The name is taken or the root overlaps another watched root.</exception>
    /// <exception cref="IOException">The root or one of its parents is a reparse point.</exception>
    public ConflictWatch Add(string directory, string? workspace = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        ReFS.NoLinks(root);
        if (byDirectory.TryGetValue(root, out var existing))
        {
            if (workspace != null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
                if (!string.Equals(existing.Name, workspace, StringComparison.Ordinal) && roots.Any(other => other != existing && other.Name == workspace))
                    throw new ArgumentException("Another watched workspace already uses this name.", nameof(workspace));
                existing.Name = workspace;
            }
            return this;
        }
        string name = workspace ?? root;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (roots.Any(other => other.Name == name))
            throw new ArgumentException("Another watched workspace already uses this name.", nameof(workspace));
        foreach (var other in roots)
            if (ReFS.Within(root, other.Root) || ReFS.Within(other.Root, root))
                throw new ArgumentException("Watched workspaces must be disjoint: " + root, nameof(directory));
        var added = new WatchedRoot(root, name);
        roots.Add(added);
        byDirectory.Add(root, added);
        return this;
    }

    /// <summary>Stops watching a directory and releases its journal subscription.</summary>
    public bool Remove(string directory)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!byDirectory.Remove(root, out var watched)) return false;
        watched.Dispose();
        roots.Remove(watched);
        return true;
    }

    /// <summary>
    /// Reads every volume journal once, applies the records to each root on that volume, and returns the new
    /// changes plus the conflicts first seen in this window. Unresolved conflicts are kept in <see cref="Pending"/>.
    /// </summary>
    public ConflictPoll Poll(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var notices = new List<WatchFallback>();
        var perRoot = new List<(WatchedRoot Root, List<ConflictingChange> Changes)>();
        long stamp = UsnFeed.NextStamp();
        bool baseline = false;
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (root.Index == null)
                {
                    if (root.NextScanTicks <= Environment.TickCount64)
                    {
                        baseline = true;
                        Rebuild(root, notices, cancellationToken);
                    }
                }
                else if (root.Reader == null && root.NextScanTicks <= Environment.TickCount64)
                {
                    Rebuild(root, notices, cancellationToken);
                }
                if (root.Reader != null)
                {
                    ReFS.NoLinks(root.Root);
                    if (SnapshotStore.Identity(root.Root) != root.Index?.RootId)
                        Rebuild(root, notices, cancellationToken);
                    else Read(root, stamp, notices, cancellationToken);
                }
            }
            catch (Exception ex) when (WatchFailure(ex))
            {
                EnterFallback(root, ex.Message, notices);
            }
            var changes = Drain(root);
            if (changes.Count > 0) perRoot.Add((root, changes));
        }
        var all = perRoot.SelectMany(entry => entry.Changes).ToList();
        all.Sort(static (x, y) =>
        {
            int order = ReFS.PathComparer.Compare(x.RelativePath, y.RelativePath);
            return order != 0 ? order : StringComparer.Ordinal.Compare(x.Workspace, y.Workspace);
        });
        var conflicts = Detect(perRoot, notices);
        var fresh = Track(conflicts);
        return new ConflictPoll(all, fresh, notices) { Baseline = baseline };
    }

    /// <summary>Waits for <see cref="ConflictWatchOptions.Interval"/> and then polls. The delay honours cancellation.</summary>
    public async Task<ConflictPoll> PollAsync(TimeSpan? interval = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await Task.Delay(interval ?? Options.Interval, cancellationToken).ConfigureAwait(false);
        return Poll(cancellationToken);
    }

    /// <summary>Polls on every interval until a conflict is reported. Cancelling stops the loop without a result.</summary>
    public async Task<PathConflict> WaitForConflictAsync(TimeSpan? interval = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval ?? Options.Interval, TimeSpan.Zero);
        while (true)
        {
            var poll = await PollAsync(interval, cancellationToken).ConfigureAwait(false);
            if (poll.Conflicts.Count > 0) return poll.Conflicts[0];
        }
    }

    /// <summary>Clears every unresolved conflict and discards accumulated change state.</summary>
    public bool Clear()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        bool any = pending.Count > 0 || roots.Any(root => root.Outstanding.Count != 0);
        pending.Clear();
        pendingOrder.Clear();
        foreach (var root in roots)
        {
            root.Dirty.Clear();
            root.Outstanding.Clear();
            root.Directories.Clear();
        }
        return any;
    }

    /// <summary>Clears one unresolved conflict by its reported relative path.</summary>
    public bool Resolve(string relativePath)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        foreach (var root in roots) root.Outstanding.Remove(relativePath);
        return pending.Remove(relativePath);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var root in roots) root.Dispose();
        roots.Clear();
        byDirectory.Clear();
        pending.Clear();
        pendingOrder.Clear();
    }

    private void Read(WatchedRoot root, long stamp, List<WatchFallback> notices, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            var reader = root.Reader;
            if (reader == null) return;
            var records = reader.Take(stamp, cancellationToken, out string? lost);
            if (lost != null)
            {
                EnterFallback(root, lost, notices);
                return;
            }
            bool catchingUp = root.CatchingUp;
            root.CatchingUp = false;
            if (records != null)
                foreach (var record in records) Apply(root, record.Change, record.Name, catchingUp, cancellationToken);
            RefreshDirectories(root, cancellationToken);
            if (root.RebuildReason == null) return;
            string reason = root.RebuildReason;
            root.RebuildReason = null;
            if (attempt >= 2)
            {
                EnterFallback(root, "The index cannot follow the journal window: " + reason, notices);
                return;
            }
            notices.Add(new(root.Name, reason, false));
            root.CatchingUp = true;
            Rebuild(root, notices, cancellationToken);
            if (root.Reader == null) return;
        }
    }

    // A rebuild indexes the tree, then reads the journal window that was opened before the walk. Frames are
    // attached to the root after the comparison, so a change made during the walk is applied on top instead of
    // being missed between two cursor reads.
    private void Rebuild(WatchedRoot root, List<WatchFallback> notices, CancellationToken cancellationToken)
    {
        root.Reader?.Dispose();
        root.Reader = null;
        TreeIndex next;
        root.Volume = ReFS.Probe(root.Root);
        string? journalFailure = null;
        if (root.Volume is { FileSystem: "ReFS", VolumeId: not null } volume)
        {
            try { root.Reader = UsnFeed.Subscribe(volume, Options); }
            catch (Exception ex) when (WatchFailure(ex)) { journalFailure = ex.Message; }
        }
        try { next = Scan(root, cancellationToken); }
        catch (Exception ex) when (WatchFailure(ex))
        {
            EnterFallback(root, ex.Message, notices);
            return;
        }
        if (root.Index != null) Diff(root.Index, next, root);
        root.Index = next;
        root.Directories.Clear();
        if (root.Reader != null)
        {
            root.NextScanTicks = 0;
            root.CatchingUp = true;
            if (root.FallbackReason != null)
            {
                notices.Add(new(root.Name, "Journal tracking resumed.", true));
                root.FallbackReason = null;
            }
            return;
        }
        EnterFallback(root, journalFailure ?? "USN tracking requires Windows and ReFS.", notices);
    }

    private void EnterFallback(WatchedRoot root, string reason, List<WatchFallback> notices)
    {
        root.Reader?.Dispose();
        root.Reader = null;
        if (!string.Equals(root.FallbackReason, reason, StringComparison.Ordinal)) notices.Add(new(root.Name, reason, false));
        root.FallbackReason = reason;
        root.NextScanTicks = Environment.TickCount64 + Math.Max(1, (long)Options.RescanInterval.TotalMilliseconds);
    }

    // One full pass without following links. Every entry is recorded with its 128-bit identity so later journal
    // records map to a relative path without opening the volume journal's own names.
    private TreeIndex Scan(WatchedRoot root, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(root.Root)) throw new DirectoryNotFoundException("The watched workspace is missing: " + root.Root);
        ReFS.NoLinks(root.Root);
        var index = new TreeIndex { RootId = SnapshotStore.Identity(root.Root) };
        var directories = new Stack<string>();
        var visited = new HashSet<Guid>();
        directories.Push("");
        int count = 0;
        while (directories.TryPop(out var relative))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = relative.Length == 0 ? root.Root : Path.Combine(root.Root, relative);
            DirectoryIdentities.Visit(directory, entry =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string child = Path.Combine(relative, entry.Name);
                if (Ignored(child)) return;
                if (++count > Options.MaxEntries)
                    throw new InvalidOperationException("The workspace exceeds the tracked entry limit.");
                string? digest = root.Reader == null && !entry.Directory && !entry.Link
                    ? ReFS.HashFile(Path.Combine(root.Root, child), cancellationToken) : null;
                index.Attach(child, new Node(entry.Id ?? Guid.Empty, entry.Directory, entry.Link,
                    entry.Length, entry.UtcTicks, entry.Attributes, digest));
                if (!entry.Directory) return;
                // Reparse points are never traversed; an identity that is already indexed would be a cycle.
                if (entry.Id is Guid id && !visited.Add(id)) return;
                directories.Push(child);
            }, cancellationToken);
        }
        return index;
    }

    private static void Diff(TreeIndex before, TreeIndex after, WatchedRoot root)
    {
        foreach (var (relative, node) in after.Paths)
        {
            var previous = before.Get(relative);
            if (previous == null)
            {
                root.Mark(relative, new(ConflictChangeKind.Created, Identity(node), node.Directory, false, true));
                continue;
            }
            if (previous.Id != node.Id || previous.Directory != node.Directory || previous.Link != node.Link)
            {
                root.Mark(relative, new(ConflictChangeKind.Modified, Identity(node), node.Directory, node.Directory, true));
                continue;
            }
            if (!node.Directory && !previous.SameState(node))
                root.Mark(relative, new(ConflictChangeKind.Modified, Identity(node), false, false, true));
        }
        foreach (var (relative, node) in before.Paths)
            if (after.Get(relative) == null)
                root.Mark(relative, new(ConflictChangeKind.Deleted, Identity(node), node.Directory, node.Directory, true));
    }

    // A journal record is only a hint. A regular file is stated; anything that can change the namespace is
    // resolved by rereading the affected directory, which also absorbs renames, replacements and links.
    private void Apply(WatchedRoot root, UsnChange change, string? name, bool catchingUp, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var index = root.Index;
        if (index == null) return;
        uint reason = change.Reason;
        const uint ambiguous = 0x10000 | 0x100000; // FILE_HARD_LINK_CHANGE, FILE_REPARSE_POINT_CHANGE
        bool structural = (reason & (ChangeJournal.NamespaceChange | ambiguous)) != 0 ||
            (change.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0;
        if (index.Ambiguous(change.FileId))
        {
            root.RebuildReason ??= "A changed path has several hard links.";
            return;
        }
        string? relative = index.PathOf(change.FileId);
        if (relative == null)
        {
            string? parent = index.PathOf(change.ParentId);
            // USN is volume-wide. A record with neither identity in this root is unrelated.
            // A newly created or imported subtree enters through its first indexed ancestor.
            if (parent == null) return;
            if (change.Attributes.HasFlag(FileAttributes.Directory))
            {
                root.Refresh(parent);
                return;
            }
            string? created = Candidate(parent, name);
            if (created == null || Ignored(created))
            {
                root.Refresh(parent);
                return;
            }
            if (!ReFS.Within(Full(root, created), root.Root)) return;
            switch (Stat(root, created, out var added))
            {
                case Presence.Present:
                    index.Attach(created, added!);
                    root.Mark(created, new(ConflictChangeKind.Created, Identity(added!), added!.Directory, false, false));
                    if (added.Directory) root.Refresh(created);
                    return;
                default:
                    root.Refresh(parent);
                    return;
            }
        }
        if (relative.Length == 0 || Ignored(relative)) return;
        if (structural || index.Get(relative) is { Link: true })
        {
            root.Refresh(ParentOf(relative));
            string? moved = index.PathOf(change.ParentId);
            if (moved != null && !ReFS.PathComparer.Equals(moved, ParentOf(relative))) root.Refresh(moved);
            return;
        }
        switch (Stat(root, relative, out var current))
        {
            case Presence.Present:
                var previous = index.Get(relative);
                if (previous != null && previous.SameState(current!))
                {
                    // A rebuild applied the same state; the record belongs to the window the walk already covered.
                    if (catchingUp) return;
                    root.Mark(relative, new(ConflictChangeKind.Modified, change.FileId, false, false, false));
                    return;
                }
                index.Attach(relative, current!);
                root.Mark(relative, new(ConflictChangeKind.Modified, Identity(current!), false, false, false));
                return;
            case Presence.Missing:
                index.Detach(relative);
                root.Mark(relative, new(ConflictChangeKind.Deleted, change.FileId, false, false, false));
                root.Refresh(ParentOf(relative));
                return;
            default:
                root.Refresh(ParentOf(relative));
                return;
        }
    }

    private void RefreshDirectories(WatchedRoot root, CancellationToken cancellationToken)
    {
        while (root.Directories.Count > 0)
        {
            string relative = root.Directories.First();
            root.Directories.Remove(relative);
            Refresh(root, relative, cancellationToken);
        }
    }

    private void Refresh(WatchedRoot root, string relative, CancellationToken cancellationToken)
    {
        var index = root.Index;
        if (index == null) return;
        var existing = index.Get(relative);
        if (existing is { Link: true }) return;
        string full = Full(root, relative);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(full))
        {
            if (relative.Length == 0)
            {
                root.RebuildReason ??= "The watched workspace root was removed.";
                return;
            }
            index.DetachAll(relative);
            root.Mark(relative, new(ConflictChangeKind.Deleted, existing == null ? null : Identity(existing), true, true, false));
            return;
        }
        ReFS.NoLinks(full);
        var present = new Dictionary<string, DirectoryIdentities.Entry>(ReFS.PathComparer);
        DirectoryIdentities.Visit(full, entry =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Ignored(Path.Combine(relative, entry.Name))) return;
            if (!present.TryAdd(entry.Name, entry)) throw new InvalidDataException("A directory reported the same name twice.");
        }, cancellationToken);
        foreach (string child in index.Children(relative).ToArray())
        {
            if (present.ContainsKey(Path.GetFileName(child))) continue;
            var removed = index.Get(child);
            index.DetachAll(child);
            root.Mark(child, new(ConflictChangeKind.Deleted, removed == null ? null : Identity(removed),
                removed?.Directory ?? false, removed?.Directory ?? false, false));
        }
        foreach (var (name, entry) in present)
        {
            string child = Path.Combine(relative, name);
            var next = new Node(entry.Id ?? Guid.Empty, entry.Directory, entry.Link, entry.Length, entry.UtcTicks, entry.Attributes);
            var previous = index.Get(child);
            if (previous == null)
            {
                index.Attach(child, next);
                root.Mark(child, new(ConflictChangeKind.Created, Identity(next), next.Directory, false, false));
                if (next.Directory) root.Refresh(child);
                continue;
            }
            if (previous.Id != next.Id || previous.Directory != next.Directory || previous.Link != next.Link)
            {
                index.Attach(child, next);
                root.Mark(child, new(ConflictChangeKind.Modified, Identity(next), next.Directory, previous.Directory || next.Directory, false));
                if (next.Directory) root.Refresh(child);
                continue;
            }
            if (!next.Directory && !previous.SameState(next))
            {
                index.Attach(child, next);
                root.Mark(child, new(ConflictChangeKind.Modified, Identity(next), false, false, false));
            }
        }
    }

    private List<PathConflict> Detect(List<(WatchedRoot Root, List<ConflictingChange> Changes)> perRoot, List<WatchFallback> notices)
    {
        var groups = new Dictionary<string, Dictionary<(string Workspace, string Path), ConflictingChange>>(ReFS.PathComparer);
        void Report(ConflictingChange x, ConflictingChange y)
        {
            string path = x.RelativePath.Length >= y.RelativePath.Length ? x.RelativePath : y.RelativePath;
            if (!groups.TryGetValue(path, out var participants)) groups[path] = participants = [];
            participants[(x.Workspace, x.RelativePath)] = x;
            participants[(y.Workspace, y.RelativePath)] = y;
        }
        // Index unresolved edits across polls. Compare ordinary files by path and ancestors,
        // without a Cartesian product of sets from every pair of workspaces.
        foreach (var (root, changes) in perRoot)
        foreach (var edit in changes)
        {
            root.Outstanding[edit.RelativePath] = edit;
            if (root.Outstanding.Count > Options.MaxEntries)
            {
                root.Outstanding.Remove(root.Outstanding.Keys.First());
                if (!notices.Any(n => n.Workspace == root.Name))
                    notices.Add(new(root.Name, "Unresolved change limit reached. Compare checkpoints for a complete merge.", false));
            }
            foreach (var other in roots)
            {
                if (other == root) continue;
                for (string p = edit.RelativePath; p.Length > 0; p = ParentOf(p))
                    if (other.Outstanding.TryGetValue(p, out var prior) && (p == edit.RelativePath || prior.Subtree))
                        Report(edit, prior);
                if (edit.Subtree)
                    foreach (var prior in other.Outstanding.Values)
                        if (Under(prior.RelativePath, edit.RelativePath)) Report(edit, prior);
            }
        }
        var conflicts = new List<PathConflict>(groups.Count);
        foreach (var (path, participants) in groups)
        {
            var changes = participants.Values.ToList();
            changes.Sort(static (x, y) =>
            {
                int order = StringComparer.Ordinal.Compare(x.Workspace, y.Workspace);
                return order != 0 ? order : StringComparer.Ordinal.Compare(x.RelativePath, y.RelativePath);
            });
            conflicts.Add(new(path, changes.AsReadOnly()));
        }
        conflicts.Sort(static (x, y) => StringComparer.Ordinal.Compare(x.RelativePath, y.RelativePath));
        return conflicts;
    }

    private List<PathConflict> Track(List<PathConflict> detected)
    {
        var fresh = new List<PathConflict>();
        foreach (var conflict in detected)
        {
            bool known = pending.TryGetValue(conflict.RelativePath, out var previous);
            if (known && Same(previous!, conflict)) continue;
            pending[conflict.RelativePath] = conflict;
            if (known) continue;
            pendingOrder.Enqueue(conflict.RelativePath);
            fresh.Add(conflict);
        }
        while (pending.Count > Options.MaxPending && pendingOrder.TryDequeue(out var oldest)) pending.Remove(oldest);
        if (pendingOrder.Count > Options.MaxPending * 2)
        {
            pendingOrder.Clear();
            foreach (var key in pending.Keys) pendingOrder.Enqueue(key);
        }
        return fresh;
    }

    private static bool Same(PathConflict a, PathConflict b)
    {
        if (a.Changes.Count != b.Changes.Count) return false;
        for (int i = 0; i < a.Changes.Count; i++)
        {
            var x = a.Changes[i];
            var y = b.Changes[i];
            if (x.Kind != y.Kind || !string.Equals(x.Workspace, y.Workspace, StringComparison.Ordinal) ||
                !ReFS.PathComparer.Equals(x.RelativePath, y.RelativePath)) return false;
        }
        return true;
    }

    private static bool Under(string path, string prefix)
    {
        if (path.Length <= prefix.Length || !path.StartsWith(prefix, PathComparison)) return false;
        char separator = path[prefix.Length];
        return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
    }

    private List<ConflictingChange> Drain(WatchedRoot root)
    {
        var changes = new List<ConflictingChange>(root.Dirty.Count);
        foreach (var (path, item) in root.Dirty)
            changes.Add(new(root.Name, path, item.Kind, item.FileId)
            {
                Directory = item.Directory,
                Subtree = item.Subtree,
                Rescanned = item.Rescanned
            });
        root.Dirty.Clear();
        return changes;
    }

    private bool Ignored(string relative) => Options.Ignore?.Invoke(relative) == true;

    private static Guid? Identity(Node node) => node.Id == Guid.Empty ? null : node.Id;

    private static string? Candidate(string parent, string? name)
    {
        if (name == null) return null;
        try { return ReFS.CheckedRelative(Path.Combine(parent, name)); }
        catch (ArgumentException) { return null; }
    }

    private static string Full(WatchedRoot root, string relative) => relative.Length == 0 ? root.Root : Path.Combine(root.Root, relative);

    private static string ParentOf(string relative) => relative.Length == 0 ? "" : Path.GetDirectoryName(relative) ?? "";

    // Reads one entry without following a reparse point. Directory identities are needed for the parent map.
    private static Presence Stat(WatchedRoot root, string relative, out Node? node)
    {
        node = null;
        string full = Full(root, relative);
        ReFS.NoLinks(Path.GetDirectoryName(full)!);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(full); }
        catch (FileNotFoundException) { return Presence.Missing; }
        catch (DirectoryNotFoundException) { return Presence.Missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Presence.Unknown; }
        bool link = (attributes & FileAttributes.ReparsePoint) != 0;
        bool directory = (attributes & FileAttributes.Directory) != 0;
        long length = 0, ticks = 0;
        if (!directory && !link)
        {
            try
            {
                var info = new FileInfo(full);
                length = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Presence.Unknown; }
        }
        Guid id = Guid.Empty;
        if (OperatingSystem.IsWindows())
        {
            try { id = Native.FileIdentity(full); }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { return Presence.Unknown; }
        }
        node = new Node(id, directory && !link, link, length, ticks, attributes);
        return Presence.Present;
    }

    private static bool WatchFailure(Exception ex) => ex is Win32Exception or NotSupportedException or
        IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException;

    private enum Presence { Missing, Present, Unknown }

    private sealed record Node(Guid Id, bool Directory, bool Link, long Length, long Ticks, FileAttributes Attributes, string? Digest = null)
    {
        internal bool SameState(Node other) => Id == other.Id && Directory == other.Directory && Link == other.Link &&
            (Directory || Length == other.Length && Ticks == other.Ticks && Mask(Attributes) == Mask(other.Attributes) &&
                (Digest == null || other.Digest == null || Digest == other.Digest));

        // The archive bit changes with every write and would make a fallback comparison report untouched files.
        private static FileAttributes Mask(FileAttributes value) => value & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint);
    }

    private sealed record DirtyState(ConflictChangeKind Kind, Guid? FileId, bool Directory, bool Subtree, bool Rescanned)
    {
        internal DirtyState? Combine(DirtyState next)
        {
            bool directory = Directory || next.Directory, subtree = Subtree || next.Subtree;
            bool rescanned = Rescanned && next.Rescanned;
            Guid? fileId = FileId ?? next.FileId;
            if (Kind == next.Kind) return new(Kind, fileId, directory, subtree, rescanned);
            if (Kind == ConflictChangeKind.Created && next.Kind == ConflictChangeKind.Deleted) return null;
            if (Kind == ConflictChangeKind.Deleted && next.Kind == ConflictChangeKind.Created)
                return new(ConflictChangeKind.Modified, fileId, directory, subtree, rescanned);
            if (Kind == ConflictChangeKind.Created) return new(ConflictChangeKind.Created, fileId, directory, subtree, rescanned);
            if (Kind == ConflictChangeKind.Deleted) return new(ConflictChangeKind.Deleted, fileId, directory, subtree, rescanned);
            return new(next.Kind, fileId, directory, subtree, rescanned);
        }
    }

    private sealed class WatchedRoot(string root, string name) : IDisposable
    {
        internal readonly string Root = root;
        internal string Name = name;
        internal TreeIndex? Index;
        internal UsnFeed.Subscription? Reader;
        internal VolumeCapabilities? Volume;
        internal string? FallbackReason;
        internal long NextScanTicks;
        internal bool CatchingUp;
        internal string? RebuildReason;
        internal readonly Dictionary<string, DirtyState> Dirty = new(ReFS.PathComparer);
        internal readonly Dictionary<string, ConflictingChange> Outstanding = new(ReFS.PathComparer);
        internal readonly HashSet<string> Directories = new(ReFS.PathComparer);

        internal void Mark(string relative, DirtyState state)
        {
            if (!Dirty.TryGetValue(relative, out var current)) Dirty[relative] = state;
            else if (current.Combine(state) is { } merged) Dirty[relative] = merged;
            else Dirty.Remove(relative);
        }

        internal void Refresh(string relative) => Directories.Add(relative);

        public void Dispose()
        {
            Reader?.Dispose();
            Reader = null;
            Index = null;
            Dirty.Clear();
            Directories.Clear();
        }
    }

    private sealed class TreeIndex
    {
        internal readonly Dictionary<string, Node> Paths = new(ReFS.PathComparer);
        private readonly Dictionary<Guid, string> ids = new();
        private readonly HashSet<Guid> aliases = [];
        private readonly Dictionary<string, HashSet<string>> children = new(ReFS.PathComparer);

        internal Node? Get(string relative) => Paths.GetValueOrDefault(relative);

        internal Guid? RootId { get; init; }
        internal string? PathOf(Guid id) => id == RootId ? "" : ids.GetValueOrDefault(id);

        internal bool Ambiguous(Guid id) => aliases.Contains(id);

        internal IEnumerable<string> Children(string relative) =>
            children.TryGetValue(relative, out var set) ? set : Array.Empty<string>();

        internal void Attach(string relative, Node node)
        {
            DetachAll(relative);
            Paths.Add(relative, node);
            if (node.Id != Guid.Empty && !ids.TryAdd(node.Id, relative)) aliases.Add(node.Id);
            Siblings(relative).Add(relative);
            if (node.Directory) children.TryAdd(relative, new(ReFS.PathComparer));
        }

        internal void Detach(string relative)
        {
            if (!Paths.Remove(relative, out var node)) return;
            if (node.Id != Guid.Empty && ids.TryGetValue(node.Id, out var current) && current == relative) ids.Remove(node.Id);
            if (children.TryGetValue(ParentOf(relative), out var siblings)) siblings.Remove(relative);
            if (node.Directory) children.Remove(relative);
        }

        internal void DetachAll(string relative)
        {
            if (relative.Length == 0)
            {
                Paths.Clear();
                ids.Clear();
                aliases.Clear();
                children.Clear();
                return;
            }
            var stack = new Stack<string>();
            stack.Push(relative);
            while (stack.TryPop(out var current))
            {
                if (children.TryGetValue(current, out var set))
                    foreach (string child in set) stack.Push(child);
                Detach(current);
            }
        }

        private HashSet<string> Siblings(string relative)
        {
            string parent = ParentOf(relative);
            if (!children.TryGetValue(parent, out var set)) children[parent] = set = new(ReFS.PathComparer);
            return set;
        }
    }
}

/// <summary>
/// One change journal session per volume for the whole process. Subscribers share the pumped window, so a
/// hundred watched roots on one volume still cost one open and one read per poll. A subscriber that falls behind
/// the retention window, or a volume whose journal disappears, is told to compare the whole tree instead.
/// </summary>
internal static class UsnFeed
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Channel> Channels = new(StringComparer.OrdinalIgnoreCase);
    private static long stamps;

    internal static long NextStamp() => Interlocked.Increment(ref stamps);

    internal readonly record struct Entry(UsnChange Change, string? Name);

    internal static Subscription Subscribe(VolumeCapabilities volume, ConflictWatchOptions options)
    {
        string key = volume.VolumeId ?? throw new NotSupportedException("USN tracking requires a volume identifier.");
        Channel channel;
        lock (Gate)
        {
            if (!Channels.TryGetValue(key, out var existing))
            {
                existing = new Channel(key, volume, options.UseJournalNames, options.MaxRecordsPerPoll, options.MaxBufferedRecords);
                using (var journal = new ChangeJournal(volume, options.UseJournalNames))
                {
                    existing.Cursor = journal.Cursor;
                    existing.HasNames = journal.HasNames;
                }
                existing.Initialized = true;
                Channels.Add(key, existing);
            }
            channel = existing;
        }
        lock (channel.Sync)
        {
            if (channel.Broken) throw new InvalidOperationException(channel.Reason ?? "The change journal is unavailable.");
            var subscription = new Subscription(channel);
            channel.Subscribers.Add(subscription);
            // The caller indexes the tree after subscribing, so its first read must cover the walk.
            channel.PumpedStamp = 0;
            return subscription;
        }
    }

    private static void Unsubscribe(Channel channel, Subscription subscription)
    {
        bool empty;
        lock (channel.Sync)
        {
            channel.Subscribers.Remove(subscription);
            empty = channel.Subscribers.Count == 0;
        }
        if (empty) Retire(channel);
    }

    private static void Retire(Channel channel)
    {
        lock (Gate)
            if (Channels.TryGetValue(channel.Key, out var found) && ReferenceEquals(found, channel))
                Channels.Remove(channel.Key);
    }

    private static void Pump(Channel channel, CancellationToken cancellationToken)
    {
        try
        {
            using var journal = new ChangeJournal(channel.Volume, channel.TryNames);
            var entries = new List<Entry>();
            journal.Read(channel.Cursor, (change, name) =>
            {
                if (entries.Count >= channel.MaxRecords)
                    throw new InvalidOperationException("A journal window exceeded the record budget.");
                entries.Add(new(change, name));
            }, cancellationToken);
            channel.HasNames = journal.HasNames;
            if (entries.Count > 0)
            {
                channel.Generation++;
                channel.Frames.Enqueue(new(channel.Generation, [.. entries]));
                channel.Buffered += entries.Count;
            }
            channel.Cursor = journal.Cursor;
            Trim(channel);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or IOException or
            UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            channel.Broken = true;
            channel.Reason = ex.Message;
            channel.Frames.Clear();
            channel.Buffered = 0;
        }
    }

    private static void Trim(Channel channel)
    {
        long keep = long.MaxValue;
        foreach (var subscriber in channel.Subscribers) keep = Math.Min(keep, subscriber.Generation);
        while (channel.Frames.Count > 0 && (channel.Frames.Peek().Generation <= keep || channel.Buffered > channel.MaxBuffered))
        {
            var frame = channel.Frames.Dequeue();
            channel.Buffered -= frame.Entries.Length;
            channel.DroppedThrough = Math.Max(channel.DroppedThrough, frame.Generation);
        }
    }

    internal sealed class Frame(long generation, Entry[] entries)
    {
        internal long Generation { get; } = generation;
        internal Entry[] Entries { get; } = entries;
    }

    internal sealed class Channel(string key, VolumeCapabilities volume, bool tryNames, int maxRecords, int maxBuffered)
    {
        internal readonly object Sync = new();
        internal readonly string Key = key;
        internal readonly VolumeCapabilities Volume = volume;
        internal readonly bool TryNames = tryNames;
        internal readonly int MaxRecords = maxRecords;
        internal readonly int MaxBuffered = maxBuffered;
        internal readonly List<Subscription> Subscribers = [];
        internal readonly Queue<Frame> Frames = new();
        internal bool Initialized;
        internal bool Broken;
        internal string? Reason;
        internal bool HasNames;
        internal UsnCursor Cursor;
        internal long Generation;
        internal long DroppedThrough;
        internal long PumpedStamp;
        internal int Buffered;
    }

    internal sealed class Subscription : IDisposable
    {
        private Channel? channel;
        private long generation;
        private bool released;

        internal Subscription(Channel channel)
        {
            this.channel = channel;
            generation = channel.Generation;
        }

        internal long Generation => generation;

        /// <summary>Returns the records that were pumped since the previous call, or a loss reason.</summary>
        internal Entry[]? Take(long stamp, CancellationToken cancellationToken, out string? lost)
        {
            lost = null;
            var current = channel;
            if (current == null) return null;
            bool retire = false;
            try
            {
                lock (current.Sync)
                {
                    if (!current.Broken && current.PumpedStamp != stamp)
                    {
                        Pump(current, cancellationToken);
                        current.PumpedStamp = stamp;
                    }
                    if (current.Broken)
                    {
                        lost = current.Reason ?? "The change journal became unavailable.";
                        retire = true;
                        return null;
                    }
                    if (generation < current.DroppedThrough)
                    {
                        lost = "The pending journal window was evicted before it could be read.";
                        return null;
                    }
                    if (generation == current.Generation) return null;
                    var entries = new List<Entry>();
                    foreach (var frame in current.Frames)
                        if (frame.Generation > generation) entries.AddRange(frame.Entries);
                    generation = current.Generation;
                    return entries.Count == 0 ? null : [.. entries];
                }
            }
            finally { if (retire) Retire(current); }
        }

        public void Dispose()
        {
            var current = channel;
            if (current == null || released) return;
            released = true;
            channel = null;
            Unsubscribe(current, this);
        }
    }
}
