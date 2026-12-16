namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Storage ancestry, not logical ancestry, determines whether a sequence of compact deltas is enough.
    // The newest mention wins, including removals and case-only renames. A GC cut, divergence or a
    // compacted root needs a manifest diff, never a speculative application of a partial chain.
    internal Dictionary<string, Item?> ChangesSince(GenerationId from, DirectoryIndex index, Revision tip, CancellationToken ct)
    {
        var changes = new Dictionary<string, Item?>(ReFS.PathComparer);
        var current = tip;
        while (current.StorageParent is { } parent)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in current.Updates)
            {
                ValidateItem(item);
                changes.TryAdd(item.Path, item);
            }
            foreach (var removed in current.Removed) changes.TryAdd(ReFS.CheckedRelative(removed), null);
            if (parent == from) return changes;
            var previous = ReadRevision(parent);
            if (previous.Depth + 1 != current.Depth) throw new InvalidDataException("Broken generation chain.");
            current = previous;
        }
        changes.Clear();
        var target = LoadAvailable(tip.Id);
        foreach (var old in index.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            var next = target.Items.GetValueOrDefault(old.Path);
            if (!old.Same(next) || old.Owner != next?.Owner || old.OwnerPath != next?.OwnerPath) changes.Add(old.Path, next);
        }
        foreach (var item in target.Items.Values)
            if (!index.Items.ContainsKey(item.Path)) changes.Add(item.Path, item);
        return changes;
    }

    private Delta ScanReturned(string root, RecycleProof proof, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.Scan);
        return ScanCore(root, proof.Basis, proof.Index, ct, meter, null, recycling: proof);
    }

    // Both parents are in the stable, identity-checked frontier. Moving the original directory back
    // before descending can save two complete subtree walks. Never overwrite another entry; an
    // occupied name is handled by the ordinary scan instead. Every move is replayed through USN.
    private static HashSet<Guid> UndoDirectoryMoves(string root, List<(string From, string To, Guid Id)> moves, CancellationToken ct)
    {
        var restored = new HashSet<Guid>();
        foreach (var (from, to, id) in moves)
        {
            ct.ThrowIfCancellationRequested();
            string source = Path.Combine(root, from), destination = Path.Combine(root, to);
            if (Path.Exists(destination)) continue;
            ReFS.NoLinks(source);
            ReFS.NoLinks(Path.GetDirectoryName(destination)!);
            if (Native.FileIdentity(source) != id) throw new InvalidDataException("Moved directory was replaced.");
            Directory.Move(source, destination);
            if (Native.FileIdentity(destination) != id || !restored.Add(id))
                throw new InvalidDataException("Ambiguous directory move.");
        }
        return restored;
    }

    // The caller holds the store collection lock and owns the moved directory. Compare live edits and
    // branch edits against the SAME fork baseline. Do not restore the old head only to overwrite it again.
    internal bool ReconcileRecycled(string root, RecycleProof proof, GenerationId head, double ratio, double byteRatio,
        bool idle, CancellationToken ct, out RecycleWork work)
    {
        work = default;
        ct.ThrowIfCancellationRequested();
        ReFS.NoLinks(root);
        if (Native.FileIdentity(root) != proof.RootId) return false;
        EnsureAvailable(head);
        var index = proof.Index;
        var tip = proof.Basis;
        if (head != tip.Id)
        {
            // A locally published tip is already decoded. Verify its on-disk digest as usual; a GC
            // rewrite or any other mismatch must take the normal manifest path instead.
            tip = proof.Saved is { } saved && saved.Revision.Id == head && Matches([new(head, saved.Digest)], ct)
                ? saved.Revision : ReadRevision(head);
            if (tip.PolicyVersion != Options.PolicyVersion) return false;
            proof.HeadChanges = ChangesSince(proof.Basis.Id, index, tip, ct);
        }
        var live = new Dictionary<string, Item?>(ReFS.PathComparer);
        var horizon = proof.Basis.Cursor!.Value;
        int scanned = 0;
        if (!idle)
        {
            var local = ScanReturned(root, proof, ct);
            scanned = local.ScannedDirectories;
            horizon = local.Cursor!.Value;
            foreach (var name in local.Removed) live.Add(name, null);
            foreach (var item in local.Updates)
                if (!live.TryAdd(item.Path, item)) throw new InvalidDataException("Duplicate live path.");
        }

        var remove = new DirectoryIndex();
        var add = new DirectoryIndex();
        var attributes = new List<Item>();
        var rebound = new Dictionary<string, Item?>(ReFS.PathComparer);
        int headWork = 0, total = index.Items.Count;
        foreach (string name in live.Keys.Union(proof.HeadChanges.Keys, ReFS.PathComparer))
        {
            ct.ThrowIfCancellationRequested();
            var old = index.Items.GetValueOrDefault(name);
            var actual = live.TryGetValue(name, out var local) ? local : old;
            var desired = proof.Target(name);
            if (desired != null && (desired.Entry.Kind is not (EntryKind.File or EntryKind.Directory) ||
                PolicyOf(desired.Path) != desired.Policy || desired.Entry.Kind == EntryKind.File && !ReFS.IsDigest(desired.Entry.Sha256)))
                return false;
            total += (desired != null ? 1 : 0) - (old != null ? 1 : 0);
            if (actual != null && (actual.Entry.FileId == null || actual.Entry.FileId == proof.RootId)) return false;
            // Never retain a foreign object just because the name, timestamp and bytes match. This also
            // prevents imported directories, their ACLs and alternate streams from crossing the boundary.
            if (actual != null && desired != null && index.Names.ContainsKey(actual.Entry.FileId!.Value) &&
                actual.Path == desired.Path && (actual.Same(desired) ||
                actual.Entry.Kind == EntryKind.Directory && desired.Entry.Kind == EntryKind.Directory))
            {
                var bound = WithIdentity(desired, actual.Entry.FileId.Value);
                if (!actual.Same(desired)) attributes.Add(bound);
                if (bound != old) rebound.Add(name, bound);
                continue;
            }
            if ((actual != null || desired != null) && proof.HeadChanges.ContainsKey(name)) headWork++;
            if (actual != null) remove.Set(actual.Path, actual);
            if (desired != null) add.Set(desired.Path, desired);
            else if (old != null) rebound.Add(name, null);
        }
        if (remove.Ambiguous) return false;
        // The entry ratio counts entries; the byte budget lets a tree with one dominant file repair a handful of
        // tiny ones instead of cloning the whole tree again. Both are admission checks for a repair that still
        // verifies every identity, journal window and replacement payload below.
        if (!WarmRepairBudget.InPlace(headWork, Math.Max(1, total), remove.Bytes + add.Bytes, index.Bytes, ratio, byteRatio,
            out bool relaxed)) return false;
        // Rebuilding every payload, with a second read of every replacement, retains no useful file
        // work. Prefer normal deletion over creating another entire large tree just to keep it idle.
        if (index.FileCount >= 256 && remove.FileCount >= index.FileCount && add.FileCount >= index.FileCount) return false;
        if (remove.Items.Count != 0 || add.Items.Count != 0 || attributes.Count != 0)
            horizon = RepairPrivate(root, proof, remove, add, attributes, rebound, horizon, ct);
        ct.ThrowIfCancellationRequested();
        proof.Commit(tip, horizon, rebound, ct);
        work = new(add.FileCount, remove.FileCount, index.FileCount - add.FileCount, scanned, relaxed ? 1 : 0);
        return true;
    }

    private static Item WithIdentity(Item item, Guid id) => item.Entry.FileId == id ? item :
        item with { Entry = item.Entry with { FileId = id } };

    private void ForFiles(int count, CancellationToken ct, Action<int> action)
    {
        int workers = Options.CloneOptions.MaxParallelism;
        if (count < 4 || workers == 1)
        {
            for (int i = 0; i < count; i++) { ct.ThrowIfCancellationRequested(); action(i); }
        }
        else Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, action);
    }

    private static Guid VerifyReplacement(string file, Item item, CancellationToken ct)
    {
        if (item.Entry.Kind == EntryKind.Directory)
        {
            using var directory = Native.OpenStoreDirectory(file);
            if ((File.GetAttributes(directory) & PortableFlags) != (item.Attributes & PortableFlags))
                throw new InvalidDataException("Invalid replacement directory attributes.");
            return Native.TryFileIdentity(directory) ?? throw new InvalidDataException("Missing replacement directory ID.");
        }
        // The guarded handle denies writers and supplies identity, metadata and the complete payload.
        using var handle = Native.OpenStoreFile(Native.LongPath(file), false, out var flags);
        if ((flags & PortableFlags) != (item.Attributes & PortableFlags) ||
            File.GetLastWriteTimeUtc(handle).Ticks != item.Entry.LastWriteUtcTicks ||
            Native.GetFileSize(handle) != item.Entry.Length || Native.TryFileIdentity(handle) is not Guid id)
            throw new InvalidDataException("Invalid replacement file metadata.");
        string digest;
        if (item.Entry.Length < SmallHashLimit) digest = ReFS.HashSmallPayload(handle, (int)item.Entry.Length, ct);
        else
        {
            using var input = new FileStream(handle, FileAccess.Read, 1);
            digest = ReFS.HashFile(input, ct, out _, HashBufferSize(item.Entry.Length));
        }
        if (digest != item.Entry.Sha256) throw new InvalidDataException("Restored content mismatch.");
        return id;
    }

    private UsnCursor RepairPrivate(string root, RecycleProof proof, DirectoryIndex remove, DirectoryIndex add,
        List<Item> attributes, Dictionary<string, Item?> rebound, UsnCursor since, CancellationToken ct)
    {
        // No recursive deletion here: an unexplained child or a changed identity invalidates the entire
        // private copy. A displaced name never authorizes operating on the object's new location.
        var files = remove.Items.Values.Where(i => i.Entry.Kind == EntryKind.File).ToArray();
        ForFiles(files.Length, ct, i => Native.DeleteVerified(Path.Combine(root, files[i].Path), files[i].Entry.FileId!.Value, false));
        foreach (var item in remove.Items.Values.Where(i => i.Entry.Kind == EntryKind.Directory).OrderByDescending(i => i.Path.Length))
        {
            ct.ThrowIfCancellationRequested();
            Native.DeleteVerified(Path.Combine(root, item.Path), item.Entry.FileId!.Value, true);
        }
        if (add.Items.Count != 0) Apply(root, new(), add, ct, privateCopy: true);
        var adjusted = new HashSet<Guid>();
        foreach (var item in attributes)
        {
            ct.ThrowIfCancellationRequested();
            string dir = Path.Combine(root, item.Path);
            ReFS.NoLinks(dir);
            var id = Native.FileIdentity(dir);
            if (id != item.Entry.FileId) throw new IOException("Returned directory was replaced.");
            File.SetAttributes(dir, item.Attributes & PortableFlags);
            adjusted.Add(id);
        }

        using var meter = Measure(StorePhase.RepairVerification);
        // Freeze BEFORE verification, not after it. Later writes still invalidate the idle proof.
        using var journal = new ChangeJournal(root);
        var created = new HashSet<Guid>();
        var replacements = add.Items.Values.ToArray();
        var identities = new Guid[replacements.Length];
        ForFiles(replacements.Length, ct, i => identities[i] = VerifyReplacement(
            Path.Combine(root, replacements[i].Path), replacements[i], ct));
        for (int i = 0; i < replacements.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var id = identities[i];
            if (!created.Add(id) || id == Guid.Empty || id == proof.RootId || proof.Index.Names.ContainsKey(id))
                throw new InvalidDataException("Invalid replacement identity.");
            rebound.Add(replacements[i].Path, WithIdentity(replacements[i], id));
        }
        int records = journal.Read(since, (change, _) =>
        {
            var id = change.FileId;
            if (id == proof.RootId) throw new InvalidDataException("Root moved during repair.");
            if (created.Contains(id) || remove.Names.ContainsKey(id)) { RecycleProof.CheckChange(change); return; }
            if (adjusted.Contains(id) && (change.Reason & ~0x80008000u) == 0) return;
            if (proof.Index.Names.ContainsKey(id) || change.ParentId == proof.RootId ||
                proof.Index.Names.ContainsKey(change.ParentId) || created.Contains(change.ParentId))
                throw new InvalidDataException("Unexpected write during repair.");
        }, ct, Options.JournalScanLimit);
        if (meter != null) { meter.HashedBytes = add.Bytes; meter.JournalRecords = records; }
        if (Native.FileIdentity(root) != proof.RootId) throw new IOException("Workspace replaced during repair.");
        return journal.Cursor;
    }
}
