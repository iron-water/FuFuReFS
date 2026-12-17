namespace FuFuReFS.Store;

/// <summary>Queued means the old path is free. Physical deletion may still be pending.</summary>
public sealed record ReclaimReceipt(bool Queued, string? Reason, long LogicalBytes);

public sealed partial class Workspace
{
    /// <summary>Stop all writers first. Detaches caller-owned roots. Falls back to Destroy when admission fails.</summary>
    public ReclaimReceipt DestroyDeferred(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            if (!binding.Owned || binding.Identity == null)
            {
                Destroy(ct);
                return new(false, binding.Owned ? "identity-unavailable" : "detached", 0);
            }
            fill?.CancelAndDrain();
            CheckIdentity();
            ReclaimReceipt result;
            using (Store.Enter(ct)) result = Store.TryRetire(binding, revision, index, ct);
            if (result.Queued) Dispose();
            else Destroy(ct);
            return result;
        }
    }
}

public sealed partial class SnapshotStore
{
    private sealed record Intent(string Root, Guid Identity, long Bytes, string? Failure = null);
    private string Trash => Path.Combine(Root, "reclaims");
    private readonly object reclaimGate = new();
    private Task<IReadOnlyList<string>>? sweep;
    private bool rescan;

    private FileStream Admission(CancellationToken ct) => AtomicFiles.Lock(PathIn("locks", "retire"), ct);

    internal ReclaimReceipt TryRetire(Binding binding, Revision? revision, DirectoryIndex? index, CancellationToken ct) =>
        TryRetireDirectory(binding.Root, binding.Identity!.Value, ct, revision, index);

    /// <summary>Queue any private store directory for the durable deferred deletion used by workspace
    /// destruction: the same admission limits, identity check, intent record, atomic rename and resumable
    /// sweep. Collection retires whole generations through it so a bounded call never waits for a recursive
    /// delete and an interruption always resumes from the recorded intent.</summary>
    internal ReclaimReceipt TryRetireDirectory(string root, Guid identity, CancellationToken ct,
        Revision? revision = null, DirectoryIndex? index = null)
    {
        if (Options.MaxPendingReclaims == 0 || Options.MaxPendingReclaimBytes == 0) return new(false, "disabled", 0);
        if (identity == Guid.Empty) return new(false, "identity-unavailable", 0);
        if (!TryEstimateRetiredBytes(root, identity, revision, index, ct, out long bytes))
        {
            bytes = 0;
            var dirs = new Stack<string>();
            dirs.Push(root);
            while (dirs.TryPop(out var dir))
            {
                ReFS.NoLinks(dir);
                DirectoryIdentities.Visit(dir, file =>
                {
                    if (file.Link) return;
                    if (file.Directory) dirs.Push(Path.Combine(dir, file.Name));
                    else bytes = checked(bytes + file.Length);
                }, ct);
                if (bytes > Options.MaxPendingReclaimBytes) return new(false, "byte-limit", bytes);
            }
        }
        else if (bytes > Options.MaxPendingReclaimBytes)
        {
            return new(false, "byte-limit", bytes);
        }
        using var gate = Admission(ct);
        ReFS.PrivateDirectory(Trash);
        FinishMoves();
        int count = 0;
        long remaining = Options.MaxPendingReclaimBytes - bytes;
        foreach (string existing in Directory.EnumerateFiles(Trash, "*.json"))
        {
            if (++count >= Options.MaxPendingReclaims) return new(false, "count-limit", bytes);
            var pending = Read<Intent>(existing);
            if (pending.Bytes < 0 || pending.Bytes > remaining) return new(false, "byte-limit", bytes);
            remaining -= pending.Bytes;
        }
        string target = Path.Combine(Trash, Guid.NewGuid().ToString("N"));
        var intent = new Intent(root, identity, bytes);
        ct.ThrowIfCancellationRequested();
        Write(target + ".pending", intent, false);
        CheckRetiredIdentity(root, intent);
        try { Directory.Move(root, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never delete by the old name after an ambiguous rename.
            CheckRetiredIdentity(root, intent);
            File.Delete(target + ".pending");
            return new(false, "move-failed: " + e.Message, bytes);
        }
        FinishMove(target, intent);
        ScheduleSweep();
        return new(true, null, bytes);
    }

    // Computes exact logical bytes from the verified baseline + continuous USN window when provable.
    // Any journal gap, directory structural mutation, link/reparse change, policy filter or identity
    // mismatch returns false so the caller falls back to full DirectoryIdentities.Visit.
    private bool TryEstimateRetiredBytes(string root, Guid rootId, Revision? revision, DirectoryIndex? index,
        CancellationToken ct, out long bytes)
    {
        bytes = 0;
        if (!OperatingSystem.IsWindows() || revision == null || index == null || rootId == Guid.Empty) return false;
        if (index.Ambiguous || index.LinkCount != 0 ||
            Options.Policy != null || revision.PolicyVersion != Options.PolicyVersion) return false;
        var cursor = revision.Fork?.Cursor ?? revision.Cursor;
        var boundRoot = revision.Fork?.RootId ?? revision.RootId;
        if (cursor is not { } since || boundRoot != rootId) return false;

        var dirtyFiles = new HashSet<string>(ReFS.PathComparer);
        var rescanDirs = new HashSet<string>(ReFS.PathComparer);
        bool fallback = false;
        try
        {
            using var journal = new ChangeJournal(root);
            ReFS.NoLinks(root);
            if (Identity(root) != rootId) return false;
            journal.Read(since, (c, _) =>
            {
                if (fallback) return;
                string? parent = c.ParentId == rootId ? "" : index.Names.GetValueOrDefault(c.ParentId);
                string? prior = index.Names.GetValueOrDefault(c.FileId);
                if (prior == null && parent == null && c.FileId != rootId) return;
                if ((c.Reason & (0x10000 | 0x100000)) != 0) { fallback = true; return; }
                bool structural = (c.Reason & ChangeJournal.NamespaceChange) != 0;
                if (c.FileId == rootId)
                {
                    if (structural) fallback = true;
                    return;
                }
                bool isDir = c.Attributes.HasFlag(FileAttributes.Directory) ||
                    prior != null && index.Items[prior].Entry.Kind == EntryKind.Directory;
                if (isDir)
                {
                    if (structural || prior == null) fallback = true;
                    return;
                }
                if (prior != null && !structural && ReFS.PathComparer.Equals(parent, Path.GetDirectoryName(prior)))
                    dirtyFiles.Add(prior);
                else
                {
                    if (parent != null) rescanDirs.Add(parent);
                    if (prior != null) rescanDirs.Add(Path.GetDirectoryName(prior)!);
                }
                if (dirtyFiles.Count + rescanDirs.Count > 256) fallback = true;
            }, ct, Options.JournalScanLimit);
            if (fallback) return false;

            ReFS.NoLinks(root);
            if (Identity(root) != rootId) return false;

            long total = index.Bytes;
            if (rescanDirs.Count > 0) dirtyFiles.RemoveWhere(p => rescanDirs.Contains(Path.GetDirectoryName(p)!));
            foreach (var dir in rescanDirs)
            {
                ct.ThrowIfCancellationRequested();
                string fullDir = dir.Length == 0 ? root : Path.Combine(root, dir);
                ReFS.NoLinks(fullDir);
                Guid expectedId = dir.Length == 0 ? rootId : (index.Items[dir].Entry.FileId ?? Guid.Empty);
                if (expectedId == Guid.Empty || Identity(fullDir) != expectedId) return false;
                if (index.Children.TryGetValue(dir, out var oldChildren))
                {
                    foreach (var childPath in oldChildren)
                        if (index.Items[childPath].Entry.Kind == EntryKind.File)
                            total -= index.Items[childPath].Entry.Length;
                }
                bool unexpectedDir = false;
                DirectoryIdentities.Visit(fullDir, entry =>
                {
                    if (unexpectedDir || entry.Link) return;
                    if (entry.Directory)
                    {
                        string childRel = dir.Length == 0 ? entry.Name : Path.Combine(dir, entry.Name);
                        if (!index.Items.TryGetValue(childRel, out var known) ||
                            known.Entry.Kind != EntryKind.Directory || known.Entry.FileId != entry.Id)
                            unexpectedDir = true;
                        return;
                    }
                    total = checked(total + entry.Length);
                }, ct);
                if (unexpectedDir) return false;
            }
            var verifiedParents = new HashSet<string>(ReFS.PathComparer);
            foreach (var rel in dirtyFiles)
            {
                ct.ThrowIfCancellationRequested();
                string parentRel = Path.GetDirectoryName(rel)!;
                if (verifiedParents.Add(parentRel))
                {
                    string parentFull = parentRel.Length == 0 ? root : Path.Combine(root, parentRel);
                    ReFS.NoLinks(parentFull);
                    Guid expectedParent = parentRel.Length == 0 ? rootId : (index.Items[parentRel].Entry.FileId ?? Guid.Empty);
                    if (expectedParent == Guid.Empty || Identity(parentFull) != expectedParent) return false;
                }
                var known = index.Items[rel];
                if (known.Entry.FileId is not Guid fileId) return false;
                string fullFile = Path.Combine(root, rel);
                using var handle = Native.OpenStoreFile(Native.LongPath(fullFile), create: false, out var flags);
                if (flags.HasFlag(FileAttributes.Directory) || flags.HasFlag(FileAttributes.ReparsePoint) ||
                    Native.TryFileIdentity(handle) != fileId) return false;
                total = checked(total - known.Entry.Length + Native.GetFileSize(handle));
            }
            if (total < 0) return false;
            bytes = total;
            return true;
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e) || e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private static void CheckRetiredIdentity(string path, Intent intent)
    {
        ReFS.NoLinks(path);
        if (intent.Identity == Guid.Empty || Identity(path) != intent.Identity)
            throw new IOException("Refusing to reclaim a replaced directory: " + path);
    }

    private static string Target(string record)
    {
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(record), "N", out _))
            throw new InvalidDataException("Invalid reclaim record: " + record);
        return Path.ChangeExtension(record, null);
    }

    // Admission serializes the durable intent, rename and unbinding across processes.
    private void FinishMoves()
    {
        foreach (string path in Directory.EnumerateFiles(Trash, "*.pending"))
        {
            var target = Target(path);
            var intent = Read<Intent>(path);
            try { _ = File.GetAttributes(target); }
            catch (FileNotFoundException) { File.Delete(path); continue; }
            FinishMove(target, intent);
        }
    }

    private void FinishMove(string target, Intent intent)
    {
        CheckRetiredIdentity(target, intent);
        string state = WorkspaceFile(intent.Root, ".json");
        if (File.Exists(state) && Read<Binding>(state) is { Owned: true } old && old.Identity == intent.Identity &&
            ReFS.PathComparer.Equals(old.Root, intent.Root)) File.Delete(state);
        File.Move(target + ".pending", target + ".json");
    }

    private void ResumeReclaims()
    {
        if (!Directory.Exists(Trash)) return;
        using var gate = Admission(default);
        ReFS.NoLinks(Trash);
        FinishMoves();
        if (Directory.EnumerateFiles(Trash, "*.json").Any()) ScheduleSweep();
    }

    private Task<IReadOnlyList<string>> ScheduleSweep()
    {
        lock (reclaimGate)
        {
            rescan = true;
            return sweep ??= Task.Run(Sweep);
        }
    }

    /// <summary>Wait for admitted work, retry prior failures once and return outstanding errors. Cancellation stops waiting only.</summary>
    public Task<IReadOnlyList<string>> DrainReclaimsAsync(CancellationToken ct = default) => ScheduleSweep().WaitAsync(ct);

    private IReadOnlyList<string> Sweep()
    {
        var errors = new List<string>();
        while (true)
        {
            lock (reclaimGate) rescan = false;
            errors.Clear();
            try
            {
                // A separate lock keeps slow recursive deletes out of the foreground admission path.
                using var worker = AtomicFiles.Lock(PathIn("locks", "sweep"), default);
                string[] jobs;
                using (Admission(default))
                {
                    if (!Directory.Exists(Trash)) jobs = [];
                    else
                    {
                        ReFS.NoLinks(Trash);
                        FinishMoves();
                        jobs = Directory.GetFiles(Trash, "*.json");
                    }
                }
                foreach (var job in jobs)
                {
                    var intent = Read<Intent>(job);
                    var target = Target(job);
                    try
                    {
                        bool exists = true;
                        try { _ = File.GetAttributes(target); }
                        catch (FileNotFoundException) { exists = false; }
                        if (exists)
                        {
                            CheckRetiredIdentity(target, intent);
                            ReFS.DeleteDirectory(target);
                        }
                        using (Admission(default)) File.Delete(job);
                    }
                    catch (Exception e)
                    {
                        errors.Add(job + " " + e.Message);
                        using (Admission(default)) Write(job, intent with { Failure = e.Message });
                    }
                }
            }
            catch (Exception e) { errors.Add(e.Message); }
            lock (reclaimGate)
            {
                if (rescan) continue;
                sweep = null;
                return errors.ToArray();
            }
        }
    }
}
