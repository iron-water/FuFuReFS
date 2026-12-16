using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuReFS.Store;

/// <summary>
/// Limits and storage for a branch-scoped <see cref="WarmPool"/>.
/// </summary>
/// <remarks>
/// <para>
/// A warm pool keeps a bounded number of ready-made fork directories so that
/// <see cref="WarmPool.RentAsync(string, CancellationToken)"/> can usually rename one into place instead of waiting for a
/// full tree clone. Warm entries are private directories with no workspace binding until they are adopted.
/// A rent has the same observable result as a direct fork,
/// but starts from an already materialized tree.
/// </para>
/// <para>
/// Warming is optional. Set <see cref="Enabled"/> to <c>false</c> to turn the pool into a direct-fork helper, or pass
/// <c>preferWarm: false</c> for a single rent. Warm requests are bounded by <see cref="MaxConcurrency"/> build slots and
/// a <see cref="QueueLimit"/>. Requests beyond the bound are skipped with <see cref="WarmPoolReport.Skipped"/> instead of
/// building an unbounded background queue. A rent may synchronously update one idle entry in a free build slot.
/// Updating a large file can cost more than a direct fork. Use preferWarm=false to bypass that work.
/// </para>
/// <para>
/// The pool only reclaims paths below the unique private directory it created (<c>pool-&lt;guid&gt;</c> below
/// <see cref="Directory"/>). It never deletes a caller directory, a store generation, or a path that merely looks similar.
/// An entry that no longer matches the branch head is rolled forward when a warm request can apply the delta cheaply,
/// and is otherwise deleted and rebuilt; <see cref="WarmPool.EvictStale"/> and dispose delete it directly.
/// </para>
/// </remarks>
public sealed record WarmPoolOptions
{
    /// <summary>Pre-build entries. When false, rents always call <see cref="SnapshotStore.Fork(string, string, CancellationToken)"/> directly.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Disable speculative builds when callers explicitly return used leases or schedule warming themselves.</summary>
    public bool AutoRefill { get; init; } = true;

    /// <summary>
    /// Base directory for pool entries. Defaults to <c>&lt;store.Root&gt;.warm</c>. The pool creates one unique child
    /// directory per pool instance and only that child is reclaimed. Keep the directory on the same volume as the usual
    /// rent destinations; a cross-volume entry cannot be renamed and is discarded.
    /// </summary>
    public string? Directory { get; init; }

    /// <summary>Maximum number of idle entries retained. Zero disables pre-building without disabling direct rents.</summary>
    public int Capacity { get; init; } = 4;

    /// <summary>Maximum number of fork builds running at the same time.</summary>
    public int MaxConcurrency { get; init; } = 2;

    /// <summary>Maximum number of warm requests waiting behind <see cref="MaxConcurrency"/> active builds.</summary>
    public int QueueLimit { get; init; } = 16;

    /// <summary>
    /// Largest fraction of entries that may differ between an idle entry and the current branch head before the entry is
    /// discarded and rebuilt instead of rolled forward in place. The fraction is the number of changed manifest entries
    /// (directories included) over the number of entries in the new head: a change of one file in a ten entry tree is
    /// <c>0.1</c>. Zero rebuilds on any change. Many deletions can exceed even a ratio of one. A roll forward uses a
    /// <see cref="WarmPoolOptions.MaxConcurrency"/> build slot, so it never adds fork concurrency. A delta that exceeds
    /// this ratio is still repaired in place when <see cref="RepairByteRatio"/> allows it.
    /// </summary>
    public double AdvanceRatio { get; init; } = 0.2;

    /// <summary>
    /// Extra budget for repairing an idle entry in place when more than <see cref="AdvanceRatio"/> of the entries
    /// changed but the change is cheap in bytes. The fraction is the bytes the repair deletes and rewrites over the
    /// bytes the entry holds now: a tree with one large file and many tiny ones may replace several tiny files without
    /// cloning the whole tree again. Such a repair never replaces more than half of the entries of the new head, and a
    /// change that also exceeds that cap is rebuilt as usual. Zero disables the byte budget and leaves the entry ratio
    /// as the only rule. It changes only which trees are patched; identity, journal and content proofs are the same.
    /// </summary>
    public double RepairByteRatio { get; init; } = 0.05;

    /// <summary>
    /// Rewrite internal absolute links after a pooled directory is renamed to its final destination. This is equivalent to
    /// calling <c>ReFS.RebaseLinksAfterMove(destination, poolEntry)</c>. Disable only when the tree cannot contain internal
    /// absolute links.
    /// </summary>
    public bool RebaseLinksAfterMove { get; init; } = true;

    internal void Validate()
    {
        if (Capacity < 0) throw new ArgumentOutOfRangeException(nameof(Capacity), "Capacity must not be negative.");
        if (MaxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(MaxConcurrency), "MaxConcurrency must be at least one.");
        if (QueueLimit < 0) throw new ArgumentOutOfRangeException(nameof(QueueLimit), "QueueLimit must not be negative.");
        if (double.IsNaN(AdvanceRatio) || AdvanceRatio < 0 || AdvanceRatio > 1)
            throw new ArgumentOutOfRangeException(nameof(AdvanceRatio), "AdvanceRatio must be between zero and one.");
        if (double.IsNaN(RepairByteRatio) || RepairByteRatio < 0 || RepairByteRatio > 1)
            throw new ArgumentOutOfRangeException(nameof(RepairByteRatio), "RepairByteRatio must be between zero and one.");
    }
}

/// <summary>Result of a <see cref="WarmPool.WarmAsync(int, CancellationToken)"/> request.</summary>
public readonly record struct WarmPoolReport(int Built, int Evicted, int Ready, bool Skipped, string? Reason)
{
    public int Advanced { get; init; }
    /// <summary>True when the request was accepted, even if capacity was already full.</summary>
    public bool Completed => !Skipped;

    /// <summary>True when at least one new entry was built by this request.</summary>
    public bool Warmed => Built > 0;

    /// <summary>True when at least one idle or newly built entry caught up with the head during this request.</summary>
    public bool RolledForward => Advanced > 0;
}

/// <summary>Point-in-time counters for diagnostics and tests.</summary>
public readonly record struct WarmPoolSnapshot(bool Enabled, string Branch, int Ready, int Capacity,
    int PendingWarmRequests, long Built, long Adopted, long Evicted, long ColdRents, long QueueRejected)
{
    public long Advanced { get; init; }
    public long AdvanceFailed { get; init; }
    /// <summary>Successful automatic returns and synchronous discards for the registered branch.</summary>
    public long Recycled { get; init; }
    /// <summary>Successful same-path handoffs without parking a tree in the idle queue.</summary>
    public long Reforked { get; init; }
    public long RecycleMisses { get; init; }
    /// <summary>Physical file work on successful automatic returns, excluding initial builds and idle updates.</summary>
    public long RepairedFiles { get; init; }
    public long RemovedFiles { get; init; }
    public long RetainedFiles { get; init; }
    public long RescannedDirectories { get; init; }
    /// <summary>Repairs that the entry ratio alone rejected and only the byte budget allowed.</summary>
    public long IncrementalRepairs { get; init; }
}

/// <summary>
/// A branch-scoped supply of pre-built fork directories. See <see cref="WarmPoolOptions"/> for the exact behavior.
/// </summary>
/// <remarks>
/// <para><b>Usage</b></para>
/// <code>
/// var store = SnapshotStore.Open(@"R:\fufu");
/// using var pool = new WarmPool(store, "main", new WarmPoolOptions
/// {
///     Capacity = 4,
///     MaxConcurrency = 2,
///     QueueLimit = 8
/// });
///
/// // Optional: pay the clone cost before the first rent.
/// var warm = await pool.WarmAsync(4);
///
/// // The destination must not exist; its parent must exist and must not be a link.
/// await using var lease = await pool.RentAsync(@"R:\work\ws-01");
/// // lease.Workspace is an ordinary workspace on the current "main" head.
/// // Publish through lease.Workspace, then dispose the lease (it only releases the lease).
/// </code>
/// <para><b>Behavior and limits</b></para>
/// <list type="bullet">
/// <item>An entry is built from one observed branch head. When <c>Head(branch)</c> advances, entries from older
/// generations are never handed out. A warm request (or the refill it schedules) rolls such an entry forward in place when
/// the generation delta is at most <see cref="WarmPoolOptions.AdvanceRatio"/> of the entries in the new head, and discards
/// it so it is rebuilt from the current head otherwise. A roll forward takes a build slot, verifies every entry it removes
/// against kind, timestamp and content hash (manifest file identities describe the directory the generation was captured
/// from, not a copy), re-reads the head afterwards, and discards the entry when it is cancelled, fails or falls further
/// behind. When several idle entries are stale, repair is best-first: the entry the pool brought to a baseline most
/// recently is tried first, and a rent that cannot patch it tries the next closest before forking directly, so one far
/// entry never costs the pool its hit. <see cref="WarmPool.EvictStale"/> stays a hard drop. A rent is a fork at the
/// head observed when the entry was
/// built or rolled forward, just like a direct fork that started at that moment; a publish racing with the rent is not
/// synchronized.</item>
/// <item>Rent prefers a ready entry, moves it to the destination, rewrites internal absolute links, and calls
/// <see cref="SnapshotStore.Attach(string, string, CancellationToken)"/> to bind the moved tree. When the move, rebase,
/// or attach fails, the freshly moved directory is removed and the rent falls back to a direct fork. Cancellation during
/// these steps removes the unpublishable copy and rethrows from the direct fork.</item>
/// <item>Pool entries are only renamed on the same volume. A cross-volume destination discards the entry and forks
/// directly instead.</item>
/// <item>Dispose signals cancellation and waits for in-flight pool operations to drain, deletes idle
/// entries and the private pool directory, then stops. It never deletes a destination, a lease, or the store itself.
/// Dispose after all rents have returned their leases.</item>
/// <item>Warm directories consume real space: up to <see cref="WarmPoolOptions.Capacity"/> full trees. They are not
/// generation references and are not counted by store GC.</item>
/// <item>The pool is an in-process optimization for a trusted caller. Do not share one pool directory between processes,
/// and do not treat a warm entry as a backup or as an immutable snapshot.</item>
/// </list>
/// </remarks>
public sealed partial class WarmPool : IDisposable, IAsyncDisposable
{
    private readonly SnapshotStore store;
    private readonly string branch;
    private readonly WarmPoolOptions options;
    private readonly string? poolRoot;
    private readonly object gate = new();
    private readonly Queue<WarmEntry> ready = new();
    private readonly Dictionary<GenerationId, int> building = new();
    private readonly SemaphoreSlim buildSlots;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ManualResetEventSlim idle = new(initialState: true);
    private int activeOperations;
    private int disposed;
    private int refilling;
    private int warmRequests;
    private int advancing;
    private long built;
    private long adopted;
    private long evicted;
    private long coldRents;
    private long queueRejected;
    private long advanced;
    private long advanceFailed;

    /// <summary>How many times one idle entry may follow a moving head before it is rebuilt instead.</summary>
    private const int MaxRollForwardAttempts = 3;

    /// <summary>
    /// Creates a pool for <paramref name="branch"/>. Construction does not clone anything; call
    /// <see cref="WarmAsync(int, CancellationToken)"/> or just rent to let background warming start.
    /// </summary>
    public WarmPool(SnapshotStore store, string branch, WarmPoolOptions? options = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        this.branch = branch;
        this.options = options ?? new WarmPoolOptions();
        this.options.Validate();
        buildSlots = new SemaphoreSlim(this.options.MaxConcurrency, this.options.MaxConcurrency);

        var configured = this.options.Directory ?? store.Root + ".warm";
        if (!Path.IsPathFullyQualified(configured))
            throw new ArgumentException("The warm pool directory must be absolute.", nameof(options));
        var baseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        if (this.options.Enabled)
        {
            if (Directory.Exists(baseDirectory)) EnsureRealDirectory(baseDirectory);
            else
            {
                var existing = baseDirectory;
                while (!Directory.Exists(existing))
                    existing = Path.GetDirectoryName(existing) ?? throw new ArgumentException("The warm pool directory has no existing ancestor.", nameof(options));
                EnsureRealDirectory(existing);
            }
            Directory.CreateDirectory(baseDirectory);
            EnsureRealDirectory(baseDirectory);

            // A unique child makes ownership unambiguous: only this pool ever writes below poolRoot.
            poolRoot = Path.Combine(baseDirectory, "pool-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(poolRoot);
        }
    }

    /// <summary>The branch this pool forks from.</summary>
    public string Branch => branch;

    /// <summary>Whether pre-building is enabled.</summary>
    public bool Enabled => options.Enabled;

    /// <summary>Current number of idle entries, older generations included until they are rolled forward or evicted.</summary>
    public int ReadyCount
    {
        get { lock (gate) return ready.Count; }
    }

    /// <summary>Snapshot of counters. Does not clone or evict anything.</summary>
    public WarmPoolSnapshot Snapshot()
    {
        lock (gate)
        {
            return new WarmPoolSnapshot(options.Enabled, branch, ready.Count, options.Capacity, Volatile.Read(ref warmRequests),
                Interlocked.Read(ref built), Interlocked.Read(ref adopted), Interlocked.Read(ref evicted),
                Interlocked.Read(ref coldRents), Interlocked.Read(ref queueRejected))
            {
                Advanced = Interlocked.Read(ref advanced), AdvanceFailed = Interlocked.Read(ref advanceFailed),
                Recycled = recycled, Reforked = reforked, RecycleMisses = recycleMisses, RepairedFiles = repairedFiles,
                RemovedFiles = removedFiles, RetainedFiles = retainedFiles, RescannedDirectories = rescannedDirectories,
                IncrementalRepairs = Interlocked.Read(ref incrementalRepairs)
            };
        }
    }

    /// <summary>
    /// Builds up to <paramref name="count"/> idle entries. Returns a skipped report when warming is disabled, capacity is
    /// zero, or the bounded build queue is full. Idle entries from an older head are rolled forward first when
    /// <see cref="WarmPoolOptions.AdvanceRatio"/> allows it. A publish during a build uses the same bounded roll forward
    /// in the existing build slot. A new entry that catches up counts as both built and advanced. Cancellation
    /// deletes entries touched by the cancelled request and rethrows.
    /// </summary>
    public async ValueTask<WarmPoolReport> WarmAsync(int count = 1, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (!options.Enabled || count == 0 || options.Capacity == 0)
            return new WarmPoolReport(0, 0, ReadyCount, Skipped: true, options.Enabled ? "capacity-zero" : "disabled");

        if (Interlocked.Increment(ref warmRequests) > options.MaxConcurrency + options.QueueLimit)
        {
            Interlocked.Decrement(ref warmRequests);
            Interlocked.Increment(ref queueRejected);
            return new WarmPoolReport(0, 0, ReadyCount, Skipped: true, "queue-full");
        }

        bool entered = false;
        try
        {
            Enter();
            entered = true;
            using var linked = LinkCancellation(cancellationToken, out var token);
            await buildSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return Build(count, token);
            }
            finally
            {
                buildSlots.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref warmRequests);
            if (entered) Exit();
        }
    }

    /// <summary>
    /// Removes idle entries that were built from a generation older than the current branch head. Unlike a warm request,
    /// which rolls an entry forward when the delta is small enough, this is a hard drop: every stale directory is deleted.
    /// </summary>
    public int EvictStale()
    {
        ThrowIfDisposed();
        if (!options.Enabled || poolRoot is null) return 0;
        Enter();
        try
        {
            var stale = new List<WarmEntry>();
            var head = store.Head(branch);
            lock (gate) KeepOnly(head, stale);
            DeleteEntries(stale);
            return stale.Count;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Returns a workspace for <paramref name="destination"/>, preferring a warm entry and falling back to a direct fork.
    /// When only entries from an older head are idle they are rolled forward inside a build slot that is free right now, so
    /// a publish followed by a rent still reuses the pool without waiting for a fork.
    /// </summary>
    /// <param name="destination">Absolute, non-existing directory whose parent exists and is not a link.</param>
    /// <param name="cancellationToken">Checked before, during and after a warm adoption and passed to the fork.</param>
    public ValueTask<WarmLease> RentAsync(string destination, CancellationToken cancellationToken = default) =>
        RentAsync(destination, preferWarm: true, cancellationToken);

    /// <summary>
    /// Returns a workspace for <paramref name="destination"/>. Set <paramref name="preferWarm"/> to false to bypass the
    /// pool for this call; a warm entry is not consumed and no refill is scheduled.
    /// </summary>
    public ValueTask<WarmLease> RentAsync(string destination, bool preferWarm, CancellationToken cancellationToken = default)
    {
        var workspace = RentCore(destination, preferWarm, cancellationToken, out bool hit);
        return ValueTask.FromResult(new WarmLease(this, workspace, workspace.Root, hit));
    }

    private Workspace RentCore(string destination, bool preferWarm, CancellationToken cancellationToken, out bool hit)
    {
        hit = false;
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var target = NormalizeDirectoryPath(destination, nameof(destination));
        ValidateRentDestination(target);

        bool staleIdle = false;
        bool usePool = preferWarm && options.Enabled && options.Capacity > 0;
        if (usePool && Enter(requireReady: true))
        {
            try
            {
                using var linked = LinkCancellation(cancellationToken, out var token);
                var head = store.Head(branch);
                var entry = TakeReady(head, out staleIdle);
                if (entry is null && staleIdle && TryEnterBuildSlot())
                {
                    // Only older entries are idle: roll them forward inside this build slot and look again, so a publish
                    // followed by a rent still reuses the pool instead of waiting for the next warm request.
                    try
                    {
                        int advancedNow = 0, evictedNow = 0;
                        ReconcileNearest(token, ref advancedNow, ref evictedNow);
                        entry = TakeReady(store.Head(branch), out staleIdle);
                    }
                    finally
                    {
                        ReleaseBuildSlot();
                    }
                }
                if (entry is { } candidate)
                {
                    var rented = Adopt(candidate, target, token);
                    if (rented is not null)
                    {
                        hit = true;
                        Interlocked.Increment(ref adopted);
                        ScheduleRefill(staleIdle, rented.Base);
                        if (registered) rented.ArmRecycle(this, candidate.Recycled);
                        return rented;
                    }
                }
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                Exit();
            }
        }

        var workspace = store.ForkDirect(branch, target, cancellationToken);
        Interlocked.Increment(ref coldRents);
        // Windows directory moves require matching path roots. A cold rent on another drive cannot use a refill.
        if (usePool && options.AutoRefill && (!OperatingSystem.IsWindows() ||
            Path.GetPathRoot(poolRoot.AsSpan()).Equals(Path.GetPathRoot(target.AsSpan()), StringComparison.OrdinalIgnoreCase)))
            ScheduleRefill(staleIdle, workspace.Base);
        if (usePool && registered) workspace.ArmRecycle(this, null);
        return workspace;
    }

    /// <summary>
    /// Cancels pending warm work, waits for in-flight pool operations, deletes idle entries and the private pool
    /// directory, and disposes the pool. Outstanding leases are not touched.
    /// </summary>
    public void Dispose()
    {
        // Enter resets idle under gate. Do not observe the old signalled state in between
        // admitting an operation and resetting it, or dispose could free that operation's slots.
        lock (gate)
        {
            if (disposed != 0) return;
            Volatile.Write(ref disposed, 1);
        }
        if (registered) store.StopReusing(branch, this);
        lifetime.Cancel();
        idle.Wait();

        var pending = new List<WarmEntry>();
        lock (gate)
        {
            while (ready.TryDequeue(out var entry)) pending.Add(entry);
        }
        DeleteEntries(pending);

        // Only the unique child created by this instance is reclaimed. The base directory is left for other pools.
        if (poolRoot != null && StillOwned(poolRoot, null)) DeletePrivateRoot(poolRoot, registered);

        lifetime.Dispose();
        idle.Dispose();
        buildSlots.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Cancels and cleans the pool. Equivalent to <see cref="Dispose"/>; closing a workspace is still the caller's job.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private WarmPoolReport Build(int count, CancellationToken cancellationToken)
    {
        if (poolRoot is null)
            return new WarmPoolReport(0, 0, ReadyCount, Skipped: true, "disabled");

        int builtNow = 0;
        int advancedNow = 0;
        int evictedNow = 0;
        var head = store.Head(branch);
        // Idle entries from older generations follow the head when the delta is small, and are replaced otherwise.
        Reconcile(head, cancellationToken, ref advancedNow, ref evictedNow);
        // Reconciliation may have followed a newer head while we were applying the delta.
        if ((advancedNow != 0 || evictedNow != 0) && MissingSlots() > 0) head = store.Head(branch);

        while (builtNow < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reserved = head;
            lock (gate)
            {
                if (!ReserveBuild(reserved)) break;
            }

            var path = Path.Combine(poolRoot, "entry-" + Guid.NewGuid().ToString("N"));
            WarmEntry? prepared = null;
            bool keep = false, materialized = false;
            try
            {
                if (registered) CheckPoolRoot();
                var index = store.PrepareFork(head, path, cancellationToken, out var tracking);
                materialized = true;
                cancellationToken.ThrowIfCancellationRequested();
                var entry = new WarmEntry(path, head, index, tracking, Epoch: NextEpoch());
                if (registered && tracking != null && index.LinkCount == 0)
                {
                    // A registered pool already uses this handoff for repaired leases. Moving a tree
                    // with internal links can change its entries, so retain full delivery checks there.
                    try { entry = entry with { Tracking = null, Recycled = store.PrepareIdle(path, tracking, cancellationToken) }; }
                    catch (Exception ex) when (ReFS.JournalUnavailable(ex)) { break; }
                }
                var latest = store.Head(branch);
                if (latest != head)
                {
                    // The copy is already materialized. Keep this build slot, but leave a newer builder or
                    // an explicit return in possession of its vacancy if it got there first.
                    lock (gate)
                    {
                        if (!ReserveBuild(latest)) break;
                        ReleaseReservation(reserved);
                        reserved = latest;
                    }
                    var result = RollForward(entry, cancellationToken);
                    if (result.Outcome != RollOutcome.Rolled)
                    {
                        if (result.Outcome != RollOutcome.Discarded) Interlocked.Increment(ref advanceFailed);
                        cancellationToken.ThrowIfCancellationRequested();
                        break;
                    }
                    entry = result.Entry;
                }
                cancellationToken.ThrowIfCancellationRequested();
                prepared = entry;
            }
            finally
            {
                lock (gate)
                {
                    ReleaseReservation(reserved);
                    // A returned lease can have filled the slot during the clone.
                    if (prepared is { } entry && disposed == 0 && ready.Count + advancing < options.Capacity)
                    {
                        ready.Enqueue(entry);
                        if (entry.Baseline != head)
                        {
                            head = entry.Baseline;
                            advancedNow++;
                            Interlocked.Increment(ref advanced);
                        }
                        keep = true;
                    }
                }
                if (!keep && DeleteOwned(path) && materialized)
                {
                    evictedNow++;
                    Interlocked.Increment(ref evicted);
                }
            }
            if (!keep) break;
            builtNow++;
            Interlocked.Increment(ref built);
        }

        return new WarmPoolReport(builtNow, evictedNow, ReadyCount, Skipped: false, Reason: null) { Advanced = advancedNow };
    }

    // Both methods run under gate. A reservation belongs to a specific generation while a clone is in flight.
    private bool ReserveBuild(GenerationId head)
    {
        int pending = building.GetValueOrDefault(head);
        if (ready.Count + advancing + pending >= options.Capacity) return false;
        building[head] = pending + 1;
        return true;
    }

    private void ReleaseReservation(GenerationId head)
    {
        if (--building[head] == 0) building.Remove(head);
    }

    private Workspace? Adopt(WarmEntry entry, string destination, CancellationToken cancellationToken)
    {
        // The rename itself rejects cross-volume moves, including mount points on the same path root.
        try
        {
            if (!StillOwned(entry.Path, entry))
            {
                Interlocked.Increment(ref evicted);
                return null;
            }
            store.MovePoolTree(entry.Path, destination, StorePhase.MoveFromPool);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteEntry(entry);
            return null;
        }

        try
        {
            if (options.RebaseLinksAfterMove && entry.Index.InternalLinks != 0)
                ReFS.RebaseLinksAfterMove(destination, entry.Path, cancellationToken);
            return store.AdoptPrepared(branch, destination, entry.Baseline, entry.Tracking, cancellationToken, entry.Recycled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException or OperationCanceledException || ReFS.JournalUnavailable(ex))
        {
            // The moved directory is a private copy prepared by this pool and the destination did not exist.
            // Removing it keeps the failure atomic; the caller then gets a clean direct fork or a real error.
            if (StillOwned(destination, entry)) TryDeleteDestination(destination);
            Interlocked.Increment(ref evicted);
            return null;
        }
    }

    /// <summary>Takes the first entry built from <paramref name="head"/>. Older entries stay idle and are reported.</summary>
    private WarmEntry? TakeReady(GenerationId head, out bool staleIdle)
    {
        WarmEntry? match = null;
        staleIdle = false;
        lock (gate)
        {
            if (ready.TryPeek(out var first) && first.Baseline == head)
            {
                ready.Dequeue();
                // Only automatic maintenance needs to know about stale entries after a hit.
                if (options.AutoRefill)
                    foreach (var other in ready)
                        if (other.Baseline != head) { staleIdle = true; break; }
                return first;
            }
            var count = ready.Count;
            for (int i = 0; i < count && ready.TryDequeue(out var entry); i++)
            {
                if (entry.Baseline.Equals(head))
                {
                    if (match is null) match = entry;
                    else ready.Enqueue(entry);
                }
                else
                {
                    staleIdle = true;
                    ready.Enqueue(entry);
                }
            }
        }
        return match;
    }

    private void KeepOnly(GenerationId head, List<WarmEntry> stale)
    {
        var count = ready.Count;
        for (int i = 0; i < count && ready.TryDequeue(out var entry); i++)
        {
            if (entry.Baseline.Equals(head)) ready.Enqueue(entry);
            else stale.Add(entry);
        }
    }

    /// <summary>
    /// Brings idle entries in line with <paramref name="head"/>. Runs inside one build slot, so rolling entries forward
    /// never adds fork concurrency. An entry either follows the head in place, or is deleted so the build loop replaces it.
    /// Entries are visited closest-first, so an interrupted pass has repaired the cheapest leaves first.
    /// </summary>
    private void Reconcile(GenerationId head, CancellationToken cancellationToken, ref int advancedNow, ref int evictedNow)
    {
        var idle = new List<WarmEntry>();
        lock (gate)
        {
            KeepOnly(head, idle);
            // A branch head only moves forward, so the entry stamped most recently is the smallest delta to head.
            idle.Sort((a, b) => b.Epoch.CompareTo(a.Epoch));
            advancing += idle.Count;
        }

        int index = 0;
        bool inFlight = false;
        try
        {
            for (; index < idle.Count; index++)
            {
                if (cancellationToken.IsCancellationRequested) break;
                inFlight = true;
                var result = RollForward(idle[index], cancellationToken);
                inFlight = false;
                if (result.Outcome == RollOutcome.Rolled)
                {
                    advancedNow++;
                    Interlocked.Increment(ref advanced);
                    if (Settle(result.Entry, keep: true)) evictedNow++;
                }
                else
                {
                    // A cancelled or failed entry cannot be trusted and one that fell too far behind is cheaper to
                    // rebuild than to patch, so both are dropped and replaced from the current head.
                    if (result.Outcome != RollOutcome.Discarded) Interlocked.Increment(ref advanceFailed);
                    if (Settle(idle[index], keep: false)) evictedNow++;
                }
                if (result.Outcome == RollOutcome.Cancelled)
                {
                    index++;
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            // An unexpected failure leaves a partly updated tree, so that entry is dropped; the rest stay idle.
            if (inFlight)
            {
                Interlocked.Increment(ref advanceFailed);
                Settle(idle[index], keep: false);
                index++;
            }
            for (; index < idle.Count; index++) Settle(idle[index], keep: true);
        }
    }

    /// <summary>
    /// Applies the generation delta to one idle entry until it matches the head. Returns the outcome instead of throwing
    /// for expected failures: the caller settles every entry exactly once. A cancelled entry may be partly updated.
    /// </summary>
    private RollResult RollForward(WarmEntry entry, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return new(RollOutcome.Cancelled, entry);
                var head = store.Head(branch);
                if (head.Equals(entry.Baseline)) return new(RollOutcome.Rolled, entry);

                // The head keeps moving: rebuild from wherever the branch ends up instead of chasing an unbounded chain.
                if (attempt == MaxRollForwardAttempts) return new(RollOutcome.Discarded, entry);

                // The store lock keeps collection from dropping generation payloads while the delta is applied.
                using (var access = store.Enter(cancellationToken))
                {
                    // A concurrent publish and GC may have retired the earlier observation before Enter succeeded.
                    head = store.Head(branch);
                    if (head == entry.Baseline) return new(RollOutcome.Rolled, entry);
                    if (entry.Recycled is { } recycledTree)
                    {
                        recycledTree.VerifyIdle(entry.Path, cancellationToken);
                        if (!store.ReconcileRecycled(entry.Path, recycledTree, head, options.AdvanceRatio, options.RepairByteRatio,
                            idle: true, cancellationToken, out var recycledWork)) return new(RollOutcome.Discarded, entry);
                        if (recycledWork.Incremental != 0) Interlocked.Increment(ref incrementalRepairs);
                        entry = entry with { Baseline = head, Epoch = NextEpoch() };
                        continue;
                    }
                    var next = store.ReadRevision(head);
                    var index = entry.Index;
                    var before = new DirectoryIndex();
                    var after = new DirectoryIndex();
                    // Fold successive storage deltas into one edit per path. A compacted or divergent tip needs a full diff.
                    // Apply checks changed paths against their contents. Origin IDs identify a different directory.
                    void Compare(Item? old, Item? current)
                    {
                        if (old?.Same(current) == true) return;
                        if (old != null) before.Set(old.Path, old with { Entry = old.Entry with { FileId = null } });
                        if (current != null) after.Set(current.Path, current);
                    }
                    var changes = store.ChangesSince(entry.Baseline, index, next, cancellationToken);
                    foreach (var (path, item) in changes) Compare(index.Items.GetValueOrDefault(path), item);
                    int changed = before.Items.Keys.Union(after.Items.Keys, ReFS.PathComparer).Count();
                    int total = Math.Max(1, index.Items.Count - before.Items.Count + after.Items.Count);
                    if (!WarmRepairBudget.InPlace(changed, total, ChangedBytes(before, after), index.Bytes,
                        options.AdvanceRatio, options.RepairByteRatio, out bool relaxed))
                        return new(RollOutcome.Discarded, entry);
                    if (relaxed) Interlocked.Increment(ref incrementalRepairs);
                    var proof = entry.Tracking;
                    proof?.VerifyForAdvance(new(entry.Path, true, entry.Baseline, entry.Baseline,
                        SnapshotStore.Identity(entry.Path)), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    store.Apply(entry.Path, before, after, cancellationToken, privateCopy: true);
                    foreach (var path in before.Items.Keys) index.Set(path, null);
                    foreach (var item in after.Items.Values) index.Set(item.Path, item);
                    // Advance checks the retained IDs against the journal and hashes every replacement.
                    entry = entry with
                    {
                        Baseline = head, Epoch = NextEpoch(), Tracking = proof?.Advance(entry.Path, next, after, cancellationToken)
                    };
                }
            }
            catch (OperationCanceledException)
            {
                return new(RollOutcome.Cancelled, entry);
            }
            catch (Exception ex) when (CanDiscard(ex))
            {
                // Missing, corrupt or rewritten trees are not worth repairing: the entry is dropped and rebuilt.
                return new(RollOutcome.Failed, entry);
            }
        }
    }

    /// <summary>Bytes a private repair deletes and rewrites: every removed entry plus every written replacement.</summary>
    private static long ChangedBytes(DirectoryIndex before, DirectoryIndex after)
    {
        long bytes = after.Bytes;
        foreach (var item in before.Items.Values)
            if (item.Entry.Kind == EntryKind.File) bytes += item.Entry.Length;
        return bytes;
    }

    /// <summary>Completes one in-flight roll forward. Returns true when the directory was deleted for room.</summary>
    private bool Settle(WarmEntry entry, bool keep)
    {
        bool queue;
        lock (gate)
        {
            advancing--;
            queue = keep && disposed == 0 && ready.Count + advancing < options.Capacity;
            if (queue) ready.Enqueue(entry);
        }
        if (queue) return false;
        DeleteEntry(entry);
        return true;
    }

    /// <summary>Deletes one private entry directory and counts it as evicted.</summary>
    private void DeleteEntry(WarmEntry entry)
    {
        if (StillOwned(entry.Path, entry) && DeleteOwned(entry.Path)) Interlocked.Increment(ref evicted);
    }

    private static bool IsAdvanceFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException ||
        ex is AggregateException aggregate && aggregate.Flatten().InnerExceptions.All(IsAdvanceFailure);

    private enum RollOutcome { Rolled, Discarded, Failed, Cancelled }

    private readonly record struct RollResult(RollOutcome Outcome, WarmEntry Entry);

    /// <summary>
    /// Schedules one bounded maintenance pass. Older idle entries force a pass even when every slot is occupied, because
    /// the pass rolls them forward instead of building more entries.
    /// </summary>
    private void ScheduleRefill(bool staleIdle, GenerationId head)
    {
        if (!options.AutoRefill || !options.Enabled || options.Capacity == 0 || Volatile.Read(ref disposed) != 0) return;
        if (Volatile.Read(ref refilling) != 0 || (!staleIdle && MissingSlots(head) <= 0)) return;
        if (Interlocked.CompareExchange(ref refilling, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                int missing = MissingSlots(head);
                if (missing > 0 || staleIdle)
                    await WarmAsync(Math.Max(missing, 1)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch
            {
                // Warming is an optional optimization. A failed refill must never fail a rent that already succeeded.
            }
            finally
            {
                Volatile.Write(ref refilling, 0);
            }
        });
    }

    /// <summary>Pending clones reserve slots for the same head only. Explicit returns still have priority.</summary>
    private int MissingSlots(GenerationId? head = null)
    {
        lock (gate) return options.Capacity - ready.Count - advancing - (head is { } id ? building.GetValueOrDefault(id) : 0);
    }

    /// <summary>Takes a build slot without waiting, so a rent never queues behind a fork.</summary>
    private bool TryEnterBuildSlot()
    {
        try { return buildSlots.Wait(0); }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>Releases a slot taken by <see cref="TryEnterBuildSlot"/>; a concurrent dispose may already own it.</summary>
    private void ReleaseBuildSlot()
    {
        try { buildSlots.Release(); }
        catch (ObjectDisposedException) { }
    }

    private bool Enter(bool requireReady = false)
    {
        lock (gate)
        {
            if (disposed != 0) throw new ObjectDisposedException(nameof(WarmPool));
            if (requireReady && ready.Count == 0) return false;
            if (activeOperations++ == 0) idle.Reset();
            return true;
        }
    }

    private void Exit()
    {
        lock (gate)
        {
            if (--activeOperations == 0) idle.Set();
        }
    }

    private void DeleteEntries(IEnumerable<WarmEntry> entries)
    {
        int removed = 0;
        foreach (var entry in entries)
            if (StillOwned(entry.Path, entry) && DeleteOwned(entry.Path)) removed++;
        if (removed > 0) Interlocked.Add(ref evicted, removed);
    }

    /// <summary>Deletes a path only when it is strictly below the private pool root. Returns false for anything else.</summary>
    private bool DeleteOwned(string path)
    {
        if (poolRoot is null || !IsUnder(path, poolRoot)) return false;
        try
        {
            ReFS.DeleteDirectory(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void DeletePrivateRoot(string path, bool onlyIfEmpty)
    {
        try
        {
            // Registered entries have their own ownership proofs. Never recursively sweep a
            // substituted directory or unrelated data left at an entry's former name.
            if (onlyIfEmpty) Directory.Delete(path);
            else ReFS.DeleteDirectory(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDestination(string destination)
    {
        try
        {
            if (!Directory.Exists(destination)) return;
            if (File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint)) return;
            ReFS.DeleteDirectory(destination);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
    }

    // Enter keeps the lifetime source alive. Only a second cancellable token needs a registration.
    private CancellationTokenSource? LinkCancellation(CancellationToken caller, out CancellationToken token)
    {
        token = lifetime.Token;
        if (!caller.CanBeCanceled) return null;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, token);
        token = linked.Token;
        return linked;
    }

    private void ValidateRentDestination(string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The warm destination already exists: " + destination);
        var parent = Path.GetDirectoryName(destination)
            ?? throw new IOException("A filesystem root cannot be a warm destination.");
        EnsureRealDirectory(parent);
        if (poolRoot is not null && (IsUnder(destination, poolRoot) || IsUnder(poolRoot, destination)))
            throw new IOException("The warm destination must not overlap the private pool directory.");
        if (string.Equals(Path.GetPathRoot(destination), destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("A filesystem root cannot be a warm destination.");
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(WarmPool));
    }

    private static string NormalizeDirectoryPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, parameterName);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("The destination must be an absolute path.", parameterName);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static void EnsureRealDirectory(string path)
    {
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Directories used by the warm pool must not pass through a link or junction: " + current);
        }
    }

    private static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private readonly record struct WarmEntry(string Path, GenerationId Baseline, DirectoryIndex Index, ForkBaseline? Tracking,
        RecycleProof? Recycled = null, long Epoch = 0);
}

/// <summary>
/// An owned lease on a workspace returned by <see cref="WarmPool.RentAsync(string, CancellationToken)"/>.
/// Disposing the lease only releases the workspace lease; the directory stays in place. Call
/// <see cref="Workspace.Destroy"/> explicitly when the tree is no longer needed.
/// </summary>
public sealed partial class WarmLease : IDisposable, IAsyncDisposable
{
    private Workspace? workspace;

    internal WarmLease(WarmPool pool, Workspace workspace, string destination, bool fromWarmPool)
    {
        this.pool = pool;
        this.workspace = workspace;
        initial = workspace.InitialBinding;
        Destination = destination;
        FromWarmPool = fromWarmPool;
        Base = workspace.Base;
    }

    /// <summary>Absolute directory of the rented workspace.</summary>
    public string Destination { get; }

    /// <summary>True when the directory was renamed out of the pool instead of forked directly.</summary>
    public bool FromWarmPool { get; }

    /// <summary>Generation this workspace is based on.</summary>
    public GenerationId Base { get; }

    /// <summary>The leased workspace. The lease owns its lifetime.</summary>
    public Workspace Workspace => workspace ?? throw new ObjectDisposedException(nameof(WarmLease));

    /// <summary>True after the lease released the workspace.</summary>
    public bool IsDisposed => Volatile.Read(ref workspace) is null;

    /// <summary>Releases the workspace lease. The directory is left untouched.</summary>
    public void Dispose()
    {
        var current = Interlocked.Exchange(ref workspace, null);
        current?.Dispose();
    }

    /// <summary>Releases the workspace lease asynchronously. The directory is left untouched.</summary>
    public ValueTask DisposeAsync()
    {
        var current = Interlocked.Exchange(ref workspace, null);
        return current is null ? ValueTask.CompletedTask : current.DisposeAsync();
    }
}
