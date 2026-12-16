namespace FuFuReFS.Store;

public sealed partial class Workspace
{
    internal bool CanRefork => binding.Owned && recyclePool != null;
    internal bool HasLease => lease != null;

    /// <summary>Consume this registered branch fork and issue a fresh workspace at the same path.
    /// Only for sequential, trusted tasks after all processes and file handles have exited. Local edits
    /// are discarded. Unlike Destroy followed by Fork, the path need not disappear between leases.</summary>
    /// <remarks>Retire the old handle even on failure. Unsupported changes may require a cold fork.
    /// After an interruption use the same incomplete-fork recovery APIs as for ForkDeferred.</remarks>
    public Workspace Refork(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            if (!binding.Owned || recyclePool == null)
                throw new InvalidOperationException("Refork requires a branch fork from EnableWorkspaceReuse.");
            return recyclePool.Refork(this, recycleProof, ct);
        }
    }

    // The caller holds Gate, the exclusive workspace lease and a shared store lock throughout.
    // Mark the on-disk binding incomplete before the first destructive operation. If the process
    // stops during repair, OpenWorkspace cannot expose a partly reverted directory as ready.
    internal Workspace? TryRefork(WarmPool pool, RecycleProof proof, double ratio, double byteRatio, CancellationToken ct, out RecycleWork work)
    {
        work = default;
        bool marked = false, handedOff = false;
        try
        {
            using var access = Store.Enter(ct);
            var head = Store.Head(pool.Branch);
            string state = Store.WorkspaceFile(Root, ".json");
            Store.WriteBinding(state, binding with { Incomplete = true, ForkSeed = null, ForkJournalBytes = 0 }, overwrite: true);
            marked = true;
            DetachProof();
            proof.Rewind(ct);
            if (!Store.ReconcileRecycled(Root, proof, head, ratio, byteRatio, idle: false, ct, out work)) return null;
            var next = Store.BindRecycled(new(Root, true, head, head, binding.Identity), proof, ct, samePath: true);
            if (Store.Head(pool.Branch) != head) return null;
            ct.ThrowIfCancellationRequested();
            Store.WriteBinding(state, next, overwrite: true);
            var fresh = new Workspace(Store, next, lease!, recycled: proof);
            fresh.ArmRecycle(pool, proof);
            lease = null; // Transfer, never close and reacquire the path lock between leases.
            handedOff = true;
            Dispose();
            return fresh;
        }
        catch (Exception e) when (marked && WarmPool.CanDiscard(e)) { return null; }
        finally
        {
            if (marked && !handedOff)
            {
                try { DestroyPermanently(CancellationToken.None); }
                finally { Dispose(); }
            }
        }
    }
}

public sealed partial class WarmPool
{
    private long reforked;
    internal static bool CanDiscard(Exception e) => IsAdvanceFailure(e) || ReFS.JournalUnavailable(e);

    internal Workspace Refork(Workspace current, RecycleProof? proof, CancellationToken ct)
    {
        Enter();
        try
        {
            if (proof != null && !current.PreferCold(branch, proof) && TryEnterBuildSlot())
            {
                var previous = proof.Basis.Id;
                try
                {
                    if (current.TryRefork(this, proof, options.AdvanceRatio, options.RepairByteRatio, ct, out var work) is { } next)
                    {
                        lock (gate)
                        {
                            reforked++;
                            RecordWork(work);
                            if (next.Base != previous) Interlocked.Increment(ref advanced);
                        }
                        return next;
                    }
                }
                finally { ReleaseBuildSlot(); }
            }
            else current.DestroyPermanently(ct);
            lock (gate) recycleMisses++;
            return RentCore(current.Root, true, ct, out _);
        }
        finally { Exit(); }
    }

    private void RecordWork(RecycleWork work)
    {
        repairedFiles += work.Repaired;
        removedFiles += work.Removed;
        retainedFiles += work.Retained;
        rescannedDirectories += work.Scanned;
        Interlocked.Add(ref incrementalRepairs, work.Incremental);
    }
}

public sealed partial class SnapshotStore
{
    internal Binding BindRecycled(Binding state, RecycleProof proof, CancellationToken ct, bool samePath = false)
    {
        using var meter = Measure(StorePhase.BindRecycled);
        return proof.Bind(state, ct, samePath);
    }

    internal void WriteBinding(string path, Binding state, bool overwrite)
    {
        using var meter = Measure(StorePhase.WriteBinding);
        Write(path, state, overwrite);
    }
}
