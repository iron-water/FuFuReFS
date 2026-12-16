using System.Collections.Concurrent;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private readonly ConcurrentDictionary<string, WarmPool> reusePools = new(StringComparer.Ordinal);

    /// <summary>Enable synchronous, journal-verified recycling for subsequent Fork(branch, ...) / Destroy()
    /// pairs on this store instance. Dispose the returned pool to unregister and remove its idle trees.</summary>
    /// <remarks>Only for trusted writers that stop all processes and close every handle before Destroy.
    /// No speculative refill. The first fork and misses still materialize a complete tree. Keep the pool
    /// private, on the same ReFS volume as destinations. No disk cache is trusted on process restart.
    /// Exact-generation, deferred, attached and reopened workspaces do not participate. Dispose on a
    /// workspace still only releases its lease. This is not an isolation boundary.</remarks>
    public WarmPool EnableWorkspaceReuse(string branch, WarmPoolOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        options ??= new() { Capacity = 1 };
        if (!options.Enabled || options.Capacity < 1)
            throw new ArgumentException("Workspace reuse needs an enabled pool with positive capacity.", nameof(options));
        var pool = new WarmPool(this, branch, options with { AutoRefill = false }, registered: true);
        if (reusePools.TryAdd(branch, pool)) return pool;
        pool.Dispose();
        throw new InvalidOperationException("Workspace reuse is already enabled for this branch.");
    }

    internal void StopReusing(string branch, WarmPool pool) => reusePools.TryRemove(new KeyValuePair<string, WarmPool>(branch, pool));
}

public sealed partial class WarmPool
{
    private readonly bool registered;
    private long recycled, recycleMisses, repairedFiles, removedFiles, retainedFiles, rescannedDirectories;

    private readonly Guid? registeredRootId;

    internal WarmPool(SnapshotStore store, string branch, WarmPoolOptions options, bool registered)
        : this(store, branch, options)
    {
        this.registered = registered;
        if (registered && poolRoot != null) registeredRootId = SnapshotStore.Identity(poolRoot);
    }

    private void CheckPoolRoot()
    {
        EnsureRealDirectory(poolRoot!);
        if (registeredRootId != null && SnapshotStore.Identity(poolRoot!) != registeredRootId)
            throw new IOException("Private pool root was replaced.");
    }

    private bool StillOwned(string path, WarmEntry? entry)
    {
        if (!registered) return true;
        try
        {
            CheckPoolRoot();
            EnsureRealDirectory(path);
            var expected = entry?.Recycled?.RootId ?? entry?.Tracking?.RootId;
            return expected == null || SnapshotStore.Identity(path) == expected;
        }
        catch (Exception ex) when (ReFS.JournalUnavailable(ex)) { return false; }
    }

    internal Workspace ForkReusable(string destination, CancellationToken ct)
    {
        // A registration can be removed between the lookup and acquiring the pool's operation lease.
        try { return RentCore(store.CheckRoot(destination), true, ct, out _); }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && Volatile.Read(ref disposed) != 0) { }
        return store.ForkDirect(branch, destination, ct);
    }

    private WarmEntry? RepairReturned(RecycleProof proof, string path, CancellationToken ct, out RecycleWork work)
    {
        proof.Rewind(ct);
        using var access = store.Enter(ct);
        var head = store.Head(branch);
        if (!store.ReconcileRecycled(path, proof, head, options.AdvanceRatio, options.RepairByteRatio, idle: false, ct, out work)) return null;
        return new WarmEntry(path, head, proof.Index, null, proof, NextEpoch());
    }
}

internal readonly record struct RecycleWork(int Repaired, int Removed, int Retained, int Scanned, int Incremental = 0);

public sealed partial class Workspace
{
    private WarmPool? recyclePool;
    private RecycleProof? recycleProof;
    private GenerationId? fullRewrite;

    // Admission hint only. Never use it to accept a tree. A same-ID rewrite of every payload
    // followed by discard normally costs a complete verified rebuild in addition to deletion.
    internal bool PreferCold(string branch, RecycleProof proof)
    {
        if (fullRewrite != Current || Current == proof.Basis.Id) return false;
        try { return Store.TryHead(branch, out var head) && head == proof.Basis.Id; }
        catch (Exception e) when (ReFS.JournalUnavailable(e)) { return false; }
    }

    internal void ArmRecycle(WarmPool pool, RecycleProof? previous)
    {
        recyclePool = pool;
        if ((binding.ForkSeed == null && previous?.InheritsIdentities != true) || binding.Identity == null || revision?.Cursor == null ||
            index?.PendingIds == null || index.Ambiguous || index.LinkCount != 0) return;
        recycleProof = previous ?? new RecycleProof(revision, index, Store.Options.JournalScanLimit);
        index.BeginLease();
    }

    internal bool Recycle(WarmPool pool, Binding initial, CancellationToken ct)
    {
        lock (Gate)
        {
            CheckIdentity();
            ct.ThrowIfCancellationRequested();
            return pool.Return(this, initial, ct, recycleProof);
        }
    }
}
