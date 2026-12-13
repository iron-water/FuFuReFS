using System.ComponentModel;

namespace FuFuReFS;

public sealed record TrackingReport(bool Incremental, int JournalRecords, long DirectoriesRechecked, string? FallbackReason)
{
    /// <summary>Distinct file names selected by known identities. Excludes whole-parent rescans.</summary>
    public long TargetedFiles { get; init; }
    public int ParentRescans { get; init; }
    public bool UsedNamedJournal { get; init; }
}

/// <summary>Reusable in-memory state for one mirror. Keep both roots stable and close writers during each sync.</summary>
public sealed class SyncTracker
{
    /// <summary>Try the read-only volume handle for names on file creates, deletes and renames. Falls back when unavailable.</summary>
    public bool UseJournalNames { get; init; }
    internal readonly object Gate = new();
    internal Index? Current;
    public UsnCursor? Cursor { get { lock (Gate) return Current?.Cursor; } }
    public void Reset() { lock (Gate) Current = null; }

    // A null set requests the whole immediate directory. A structural event always wins over a data hint.
    internal sealed class Changes : Dictionary<string, HashSet<string>?>
    {
        internal Changes() : base(ReFS.PathComparer) { }
        internal readonly HashSet<string> NamespaceParents = new(ReFS.PathComparer);
        internal void AddFile(string parent, string name)
        {
            if (!TryGetValue(parent, out var names)) this[parent] = names = new(ReFS.PathComparer);
            names?.Add(name);
        }
    }

    internal sealed class Index(string source, string destination, LinkMapping map, bool timestamps)
    {
        internal UsnCursor Cursor;
        private sealed class Slot(string parent, string name, Guid original, bool link)
        {
            internal readonly string Parent = parent, Name = name;
            internal readonly Guid Original = original;
            internal readonly bool Link = link;
            internal Guid Mirror;
        }
        private sealed record DirectoryPair(Guid Original, Guid Mirror, Dictionary<string, Slot> Files);
        private readonly Dictionary<Guid, string> directories = new();
        private readonly Dictionary<string, DirectoryPair> pairs = new(ReFS.PathComparer);
        private readonly Dictionary<Guid, Slot> files = new();
        private readonly HashSet<Guid> aliases = [];

        internal bool Matches(string src, string dst, LinkMapping links, bool preserve) =>
            source == src && destination == dst && map == links && timestamps == preserve &&
            pairs[""].Original == Native.FileIdentity(src) && pairs[""].Mirror == Native.FileIdentity(dst);

        private void Bind(Guid id, Slot slot)
        {
            // An ambiguous identity (e.g. hard links) must never select just one name.
            if (!files.TryAdd(id, slot)) aliases.Add(id);
        }

        internal void Refresh(Changes? changed, CancellationToken ct)
        {
            var pending = new Stack<string>();
            if (changed == null) pending.Push("");
            else foreach (var (relative, names) in changed)
            {
                ct.ThrowIfCancellationRequested();
                if (names == null || names.Count > 8 || changed.NamespaceParents.Contains(relative)) { pending.Push(relative); continue; }
                // A data-only pass only replaces destination files. Preserve the source identity and all siblings.
                var pair = pairs[relative];
                foreach (var name in names)
                {
                    var slot = pair.Files[name];
                    var next = Native.FileIdentity(Path.Combine(destination, relative, name));
                    if (next == slot.Mirror) continue;
                    files.Remove(slot.Mirror);
                    slot.Mirror = next;
                    Bind(next, slot);
                }
            }
            // A rename can reuse a file ID in a different parent. Detach both old bindings before indexing either side.
            if (changed != null) foreach (var parent in pending)
            {
                var previous = pairs[parent].Files;
                foreach (var slot in previous.Values)
                {
                    files.Remove(slot.Original);
                    files.Remove(slot.Mirror);
                }
                previous.Clear();
            }
            while (pending.TryPop(out var relative))
            {
                ct.ThrowIfCancellationRequested();
                string from = Path.Combine(source, relative), to = Path.Combine(destination, relative);
                if (!pairs.TryGetValue(relative, out var pair))
                {
                    pair = new(Native.FileIdentity(from), Native.FileIdentity(to), new(ReFS.PathComparer));
                    if (!directories.TryAdd(pair.Original, relative) || !directories.TryAdd(pair.Mirror, relative))
                        throw new InvalidDataException("Ambiguous directory identity.");
                    pairs.Add(relative, pair);
                }
                DirectoryIdentities.Visit(from, entry =>
                {
                    if (entry.Directory)
                    {
                        if (changed == null) pending.Push(Path.Combine(relative, entry.Name));
                        else if (!pairs.ContainsKey(Path.Combine(relative, entry.Name))) throw new InvalidDataException("New directory during refresh.");
                        return;
                    }
                    var slot = new Slot(relative, entry.Name, entry.Id!.Value, entry.Link);
                    if (!pair.Files.TryAdd(entry.Name, slot)) throw new InvalidDataException("Ambiguous file name.");
                    Bind(slot.Original, slot);
                }, ct);
                int matched = 0;
                DirectoryIdentities.Visit(to, entry =>
                {
                    if (entry.Directory) return;
                    if (!pair.Files.TryGetValue(entry.Name, out var slot) || slot.Link != entry.Link)
                        throw new InvalidDataException("Mirror changed during indexing.");
                    slot.Mirror = entry.Id!.Value;
                    Bind(slot.Mirror, slot);
                    matched++;
                }, ct);
                if (matched != pair.Files.Count) throw new InvalidDataException("Incomplete mirror index.");
            }
        }

        internal Changes ReadDirty(ChangeJournal journal, out int count, CancellationToken ct)
        {
            var dirty = new Changes();
            count = journal.Read(Cursor, (change, name) =>
            {
                const uint ambiguous = 0x10000 | 0x100000; // hard link, reparse
                const uint structural = ChangeJournal.NamespaceChange | ambiguous;
                bool topology = (change.Reason & structural) != 0;
                bool knownParent = directories.TryGetValue(change.ParentId, out var parent);
                if (topology && (directories.ContainsKey(change.FileId) || knownParent && change.Attributes.HasFlag(FileAttributes.Directory)))
                    throw new InvalidDataException("Directory topology changed.");
                if (aliases.Contains(change.FileId)) throw new InvalidDataException("Changed file has multiple names.");
                files.TryGetValue(change.FileId, out var slot);
                if (name != null && knownParent && (change.Reason & ambiguous) == 0 &&
                    (change.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 && slot?.Link != true)
                {
                    // Names only filter a fresh enumeration. No journal-provided path is used to open or delete a file.
                    dirty.NamespaceParents.Add(parent!);
                    dirty.AddFile(parent!, name);
                    if (slot != null)
                    {
                        dirty.NamespaceParents.Add(slot.Parent);
                        dirty.AddFile(slot.Parent, slot.Name);
                    }
                    return;
                }
                if (slot != null)
                {
                    if (topology || slot.Link || parent != slot.Parent || change.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        dirty[slot.Parent] = null;
                    else
                    {
                        dirty.AddFile(slot.Parent, slot.Name);
                        return;
                    }
                }
                if (knownParent) dirty[parent!] = null;
            }, ct);
            return dirty;
        }

        internal void ValidateParents(Changes changed, int workers, CancellationToken ct)
        {
            if (changed.Count < 8 || workers == 1)
            {
                foreach (var relative in changed.Keys) Validate(relative);
                return;
            }
            // Only read the index in parallel. Complete all identity checks before the first mirror write.
            try
            {
                Parallel.ForEach(changed.Keys, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, Validate);
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(ReFS.JournalUnavailable))
            {
                throw new InvalidDataException("Cannot validate changed directories: " + ex.InnerExceptions[0].Message, ex);
            }

            void Validate(string relative)
            {
                ct.ThrowIfCancellationRequested();
                if (relative.Length == 0) return; // Checked by Matches.
                var pair = pairs[relative];
                string from = Path.Combine(source, relative), to = Path.Combine(destination, relative);
                ReFS.NoLinks(from);
                ReFS.NoLinks(to);
                if (Native.FileIdentity(from) != pair.Original || Native.FileIdentity(to) != pair.Mirror)
                    throw new InvalidDataException("Parent identity changed.");
            }
        }
    }
}

public static partial class ReFS
{
    internal static bool JournalUnavailable(Exception ex) => ex is Win32Exception or NotSupportedException or
        IOException or UnauthorizedAccessException or InvalidDataException;

    private static SyncReport SyncTracked(string src, string dest, LinkMapping map, CloneOptions o, Meter? meter, CancellationToken ct)
    {
        var tracker = o.Tracker!;
        lock (tracker.Gate)
        {
            ct.ThrowIfCancellationRequested();
            var index = tracker.Current;
            tracker.Current = null; // Only publish a cursor after both synchronization and indexing succeed.
            SyncTracker.Changes? dirty = null;
            string? reason = null;
            int records = 0;
            bool named = false;
            var volume = Probe(src);
            bool supported = volume is { FileSystem: "ReFS", VolumeId: not null } &&
                Probe(Path.GetDirectoryName(dest)!).VolumeId == volume.VolumeId;
            if (!supported) reason = "Tracking requires two roots on one ReFS volume.";
            else if (index == null || !Directory.Exists(dest)) reason = "Initial scan or missing mirror.";
            else
            {
                NoLinks(dest);
                try
                {
                    using var journal = new ChangeJournal(volume, tracker.UseJournalNames);
                    if (index.Matches(src, dest, map, o.PreserveTimestamps))
                    {
                        var cursor = journal.Cursor;
                        SyncTracker.Changes changes;
                        try
                        {
                            changes = index.ReadDirty(journal, out records, ct);
                            named = journal.HasNames;
                        }
                        catch (Win32Exception) when (journal.HasNames)
                        {
                            using var ordinary = new ChangeJournal(volume);
                            changes = index.ReadDirty(ordinary, out records, ct);
                            cursor = ordinary.Cursor;
                        }
                        index.ValidateParents(changes, o.MaxParallelism, ct);
                        dirty = changes;
                        if (dirty.Count == 0)
                        {
                            index.Cursor = cursor;
                            tracker.Current = index;
                            return new SyncReport { Timings = meter?.Finish(), Tracking = new(true, records, 0, null) { UsedNamedJournal = named } };
                        }
                    }
                    else reason = "Roots or mapping changed.";
                }
                catch (Exception e) when (JournalUnavailable(e)) { reason = e.Message; }
            }

            var verified = o with { Tracker = null, VerifyContents = true };
            SyncReport result = dirty == null ? SyncDirectory(src, dest, verified, ct) :
                SyncDirectoryCore(src, dest, map, Cluster(src, dest, o.Mode), verified, meter, ct, dirty);
            if (supported)
            {
                try
                {
                    // Caller keeps the source stable and owns the destination exclusively throughout this sync.
                    using var completed = new ChangeJournal(volume);
                    var next = completed.Cursor;
                    if (dirty == null) index = new(src, dest, map, o.PreserveTimestamps);
                    else if (index!.Cursor.JournalId != next.JournalId || index.Cursor.VolumeId != next.VolumeId)
                        throw new InvalidDataException("Journal changed during sync.");
                    index!.Refresh(dirty, ct);
                    index.Cursor = next;
                    tracker.Current = index;
                }
                catch (Exception ex) when (JournalUnavailable(ex)) { reason = ex.Message; }
            }
            var phases = result.Timings ?? meter?.Finish();
            return result with
            {
                Timings = phases == null ? null : phases with { Elapsed = meter!.Elapsed },
                Tracking = new(dirty != null, records, result.DirectoriesScanned, reason)
                {
                    UsedNamedJournal = named,
                    TargetedFiles = dirty?.Values.Sum(names => (long)(names?.Count ?? 0)) ?? 0,
                    ParentRescans = dirty?.Values.Count(names => names == null) ?? 0
                }
            };
        }
    }
}
