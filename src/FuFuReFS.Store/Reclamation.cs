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
            using (Store.Enter(ct)) result = Store.TryRetire(binding, ct);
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

    internal ReclaimReceipt TryRetire(Binding binding, CancellationToken ct) =>
        TryRetireDirectory(binding.Root, binding.Identity!.Value, ct);

    /// <summary>Queue any private store directory for the durable deferred deletion used by workspace
    /// destruction: the same admission limits, identity check, intent record, atomic rename and resumable
    /// sweep. Collection retires whole generations through it so a bounded call never waits for a recursive
    /// delete and an interruption always resumes from the recorded intent.</summary>
    internal ReclaimReceipt TryRetireDirectory(string root, Guid identity, CancellationToken ct)
    {
        if (Options.MaxPendingReclaims == 0 || Options.MaxPendingReclaimBytes == 0) return new(false, "disabled", 0);
        if (identity == Guid.Empty) return new(false, "identity-unavailable", 0);
        long bytes = 0;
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
