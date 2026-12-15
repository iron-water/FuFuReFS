namespace FuFuReFS.Store;

// Single owner: active workspace -> private repair -> idle queue -> active workspace. No shared
// mutable directory index and no persisted trust in an idle entry. The original fork's full walk
// established the names, identities and metadata; every subsequent handoff must bridge its USN window.
internal sealed class RecycleProof(Revision basis, DirectoryIndex index, int scanLimit)
{
    internal DirectoryIndex Index { get; } = index;
    internal Revision Basis { get; private set; } = basis;
    internal Guid RootId { get; } = basis.RootId!.Value;
    private byte[] vector = index.PendingIds!;
    private Dictionary<string, int>? offsets;
    internal Dictionary<string, Item?> HeadChanges { get; set; } = new(ReFS.PathComparer);
    internal Item? Target(string name) => HeadChanges.TryGetValue(name, out var item) ? item : Index.Items.GetValueOrDefault(name);

    // Only the last successfully persisted checkpoint of this exact live index can supply hashes.
    // Both the original lease and the shorter checkpoint-to-return interval must remain provable.
    private UsnCursor? checkpoint;
    private UsnCursor? summarized;

    // Only committed, uninterrupted same-parent, same-file edits are representable by the lease's
    // existing undo map. If any interval is unsafe, keep the original full-window verification.
    internal void NoteWindow(UsnCursor? from, UsnCursor? to)
    {
        if (from == (summarized ?? Basis.Cursor)) summarized = to;
    }

    internal void SeedFrontier(HashSet<string> paths, HashSet<Guid> ids, CancellationToken ct)
    {
        if (checkpointFiles == null || checkpoint != Basis.Cursor) return;
        foreach (var (path, item) in checkpointFiles)
        {
            ct.ThrowIfCancellationRequested();
            paths.Add(path);
            ids.Add(item.Entry.FileId!.Value);
        }
    }
    private bool checkpointHasOriginalIds;
    internal bool InheritsIdentities { get; private set; }
    internal (Revision Revision, byte[] Digest)? Saved { get; private set; }
    private Dictionary<string, Item>? checkpointFiles;

    internal void NoteCheckpoint(Revision? current, byte[]? digest)
    {
        if (current == null || current.Id == Basis.Id || (current.Fork?.RootId ?? current.RootId) != RootId ||
            current.PolicyVersion != Basis.PolicyVersion) return;
        checkpoint = current.Fork?.Cursor ?? current.Cursor;
        if (digest != null) Saved = (current, digest);
    }

    internal void Rewind(CancellationToken ct)
    {
        if (checkpoint != null) checkpointFiles = new(ReFS.PathComparer);
        checkpointHasOriginalIds = Index.RewindLease(ct, checkpointFiles);
        if (checkpointHasOriginalIds && checkpoint != null && checkpoint == summarized)
            Basis = Basis with { Cursor = checkpoint };
    }

    // For a summarized lease, the frontier already visits exactly the post-checkpoint records.
    // Otherwise replay the shorter suffix separately: earlier writes must not invalidate saved hashes.
    internal void InvalidateLaterEdit(string path)
    {
        if (checkpoint == Basis.Cursor) checkpointFiles?.Remove(path);
    }

    internal void FenceCheckpoint(ChangeJournal journal, CancellationToken ct)
    {
        if (checkpointFiles is not { Count: > 0 } files || checkpoint is not { } since || since == Basis.Cursor) return;
        journal.Read(since, (change, _) =>
        {
            if (Index.Names.TryGetValue(change.FileId, out var path)) files.Remove(path);
        }, ct, scanLimit);
    }

    // The caller still verifies identity via a guarded path or the directory's identity listing.
    internal Item? Captured(string path) => checkpointFiles?.GetValueOrDefault(path);

    private const uint Close = 0x80000000, Rename = 0x3000, BasicInfo = 0x8000, Data = 0x7;
    internal static bool IsFileEdit(UsnChange change) => (change.Reason & ~(Data | BasicInfo | Close)) == 0 &&
        (change.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    internal static void CheckRootMove(UsnChange change)
    {
        if ((change.Reason & ~(Rename | Close)) != 0) throw new InvalidDataException("Workspace root metadata changed.");
    }

    internal static void CheckChange(UsnChange change)
    {
        // In particular, never accept stream, ACL, hard link, reparse or unknown reasons.
        if ((change.Reason & ~(Data | BasicInfo | ChangeJournal.NamespaceChange | Close)) != 0 ||
            (change.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsupported workspace mutation.");
    }

    internal bool CanRetain(string name, DirectoryIdentities.Entry info) =>
        info.Id is Guid id && Index.Names.ContainsKey(id) && Target(name) is { Entry.Kind: EntryKind.File } target &&
        target.Path == name && target.Entry.Length == info.Length && target.Entry.LastWriteUtcTicks == info.UtcTicks;

    internal void VerifyIdle(string path, CancellationToken ct)
    {
        ReFS.NoLinks(path);
        using var journal = new ChangeJournal(path);
        journal.Read(Basis.Cursor!.Value, (change, _) =>
        {
            if (change.FileId == RootId) CheckRootMove(change);
            else if (Index.Names.ContainsKey(change.FileId) || change.ParentId == RootId || Index.Names.ContainsKey(change.ParentId))
                throw new InvalidDataException("Private recycled tree changed before delivery.");
        }, ct, scanLimit);
        if (Native.FileIdentity(path) != RootId) throw new InvalidDataException("Recycled root was replaced.");
        Basis = Basis with { Cursor = journal.Cursor };
    }

    internal Binding Bind(Binding binding, CancellationToken ct, bool samePath)
    {
        if (binding.Identity != RootId || binding.Current != Basis.Id || Index.Ambiguous || Index.Names.Count != Index.Items.Count)
            throw new InvalidDataException("Invalid recycled binding.");
        VerifyIdle(binding.Root, ct);
        Index.PendingIds = vector;
        // A matching, locally published generation already contains the same physical identities
        // and root. On a fixed path OpenWorkspace can use its (earlier) journal cursor just like
        // reopening immediately after Publish. A moved tree still gets a fresh, full recovery seed.
        if (samePath && InheritsIdentities) return binding;
        var cursor = Basis.Cursor!.Value;
        return binding with { ForkSeed = ForkBaseline.Encode(binding, Basis.PolicyVersion, cursor, vector), ForkJournalBytes = cursor.MaximumSize };
    }

    internal void Commit(Revision tip, UsnCursor horizon, Dictionary<string, Item?> rebound, CancellationToken ct)
    {
        bool topology = false, identities = false;
        foreach (var (name, item) in rebound)
        {
            ct.ThrowIfCancellationRequested();
            var old = Index.Items.GetValueOrDefault(name);
            topology |= old?.Path != item?.Path || old?.Entry.Kind != item?.Entry.Kind;
            identities |= old?.Entry.FileId != item?.Entry.FileId;
            Index.Set(name, null);
        }
        foreach (var item in rebound.Values) if (item != null) Index.Set(item.Path, item);
        if (Index.Ambiguous || Index.Names.Count != Index.Items.Count || Index.Names.ContainsKey(RootId) || Index.Names.ContainsKey(Guid.Empty))
            throw new InvalidDataException("Duplicate or missing recycled identity.");
        // Topology edits may change the ordinal positions in the v2 identity vector. Ordinary edits
        // change only the replaced slots. Never mutate an array already referenced by a checkpoint.
        if (topology || identities && offsets == null)
        {
            var entries = Index.Tree().Entries;
            offsets = new(entries.Count, ReFS.PathComparer);
            vector = new byte[checked(16 * entries.Count)];
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                offsets.Add(entries[i].RelativePath, i * 16);
                entries[i].FileId!.Value.TryWriteBytes(vector.AsSpan(i * 16));
            }
        }
        else if (identities)
        {
            vector = (byte[])vector.Clone();
            foreach (var item in rebound.Values)
                if (item != null) item.Entry.FileId!.Value.TryWriteBytes(vector.AsSpan(offsets![item.Path]));
        }
        // The published parent already persisted the exact same IDs. Subsequent deltas can inherit
        // them just like a second checkpoint on one active workspace.
        InheritsIdentities = !identities && !topology && (tip.Id == Basis.Id ? InheritsIdentities :
            checkpointHasOriginalIds && Saved is { } saved && ReferenceEquals(saved.Revision, tip));
        Saved = null;
        checkpoint = summarized = null;
        checkpointFiles = null;
        HeadChanges.Clear();
        Basis = tip with { RootId = RootId, Cursor = horizon, Fork = null };
    }
}
