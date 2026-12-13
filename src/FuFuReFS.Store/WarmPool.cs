using System;
using System.Collections.Generic;
using System.ComponentModel;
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
/// full tree clone. Warm entries are ordinary directories created by <see cref="SnapshotStore.Fork(string, string, CancellationToken)"/>;
/// the preparation lease is released immediately. A rent therefore has the same observable result as a direct fork,
/// but starts from an already materialized tree.
/// </para>
/// <para>
/// Warming is optional. Set <see cref="Enabled"/> to <c>false</c> to turn the pool into a direct-fork helper, or pass
/// <c>preferWarm: false</c> for a single rent. Warm requests are bounded by <see cref="MaxConcurrency"/> build slots and
/// a <see cref="QueueLimit"/>. Requests beyond the bound are skipped with <see cref="WarmPoolReport.Skipped"/> instead of
/// building an unbounded background queue. Rents never wait for a warm entry: when no compatible entry exists they fork
/// directly, which cannot be slower than waiting for the same fork to finish.
/// </para>
/// <para>
/// The pool only reclaims paths below the unique private directory it created (<c>pool-&lt;guid&gt;</c> below
/// <see cref="Directory"/>). It never deletes a caller directory, a store generation, or a path that merely looks similar.
/// Stale entries are evicted whenever the branch head changes, on <see cref="WarmPool.EvictStale"/> and on dispose.
/// </para>
/// </remarks>
public sealed record WarmPoolOptions
{
    /// <summary>Pre-build entries. When false, rents always call <see cref="SnapshotStore.Fork(string, string, CancellationToken)"/> directly.</summary>
    public bool Enabled { get; init; } = true;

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
    }
}

/// <summary>Result of a <see cref="WarmPool.WarmAsync(int, CancellationToken)"/> request.</summary>
public readonly record struct WarmPoolReport(int Built, int Evicted, int Ready, bool Skipped, string? Reason)
{
    /// <summary>True when the request was accepted, even if capacity was already full.</summary>
    public bool Completed => !Skipped;

    /// <summary>True when at least one new entry was built by this request.</summary>
    public bool Warmed => Built > 0;
}

/// <summary>Point-in-time counters for diagnostics and tests.</summary>
public readonly record struct WarmPoolSnapshot(bool Enabled, string Branch, int Ready, int Capacity,
    int PendingWarmRequests, long Built, long Adopted, long Evicted, long ColdRents, long QueueRejected);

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
/// generations are deleted and never handed out. A rent is a fork at the head observed when the entry was built, just
/// like a direct fork that started at that moment; a publish racing with the rent is not synchronized.</item>
/// <item>Rent prefers a ready entry, moves it to the destination, rewrites internal absolute links, and calls
/// <see cref="SnapshotStore.Attach(string, string, CancellationToken)"/> to bind the moved tree. When the move, rebase,
/// or attach fails, the freshly moved directory is removed and the rent falls back to a direct fork. Cancellation during
/// these steps removes the unpublishable copy and rethrows from the direct fork.</item>
/// <item>Pool entries are only renamed on the same volume. A cross-volume destination discards the entry and forks
/// directly instead.</item>
/// <item>Dispose cancels pending warm requests, waits up to ten seconds for in-flight pool operations, deletes idle
/// entries and the private pool directory, then stops. It never deletes a destination, a lease, or the store itself.
/// Dispose after all rents have returned their leases.</item>
/// <item>Warm directories consume real space: up to <see cref="WarmPoolOptions.Capacity"/> full trees. They are not
/// generation references and are not counted by store GC.</item>
/// <item>The pool is an in-process optimization for a trusted caller. Do not share one pool directory between processes,
/// and do not treat a warm entry as a backup or as an immutable snapshot.</item>
/// </list>
/// </remarks>
public sealed class WarmPool : IDisposable, IAsyncDisposable
{
    private readonly SnapshotStore store;
    private readonly string branch;
    private readonly WarmPoolOptions options;
    private readonly string? poolRoot;
    private readonly object gate = new();
    private readonly Queue<WarmEntry> ready = new();
    private readonly SemaphoreSlim buildSlots;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ManualResetEventSlim idle = new(initialState: true);
    private int activeOperations;
    private int disposed;
    private int refilling;
    private int warmRequests;
    private long built;
    private long adopted;
    private long evicted;
    private long coldRents;
    private long queueRejected;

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

    /// <summary>Current number of idle entries.</summary>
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
                Interlocked.Read(ref coldRents), Interlocked.Read(ref queueRejected));
        }
    }

    /// <summary>
    /// Builds up to <paramref name="count"/> idle entries. Returns a skipped report when warming is disabled, capacity is
    /// zero, or the bounded build queue is full. Cancellation deletes entries built by the cancelled request and rethrows.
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

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        Enter();
        try
        {
            await buildSlots.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                return Build(count, linked.Token);
            }
            finally
            {
                buildSlots.Release();
            }
        }
        finally
        {
            Exit();
            Interlocked.Decrement(ref warmRequests);
        }
    }

    /// <summary>Removes idle entries that were built from a generation older than the current branch head.</summary>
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
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var target = NormalizeDirectoryPath(destination, nameof(destination));
        ValidateRentDestination(target);

        if (preferWarm && options.Enabled && poolRoot is not null)
        {
            Enter();
            try
            {
                var stale = new List<WarmEntry>();
                var head = store.Head(branch);
                var entry = TakeReady(head, stale);
                DeleteEntries(stale);
                if (entry is { } candidate)
                {
                    var lease = Adopt(candidate, target, cancellationToken);
                    if (lease is not null)
                    {
                        Interlocked.Increment(ref adopted);
                        ScheduleRefill();
                        return ValueTask.FromResult(lease);
                    }
                }
            }
            finally
            {
                Exit();
            }
        }

        var workspace = store.Fork(branch, target, cancellationToken);
        Interlocked.Increment(ref coldRents);
        if (preferWarm && options.Enabled) ScheduleRefill();
        return ValueTask.FromResult(new WarmLease(workspace, target, fromWarmPool: false));
    }

    /// <summary>
    /// Cancels pending warm work, waits for in-flight pool operations, deletes idle entries and the private pool
    /// directory, and disposes the pool. Outstanding leases are not touched.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        idle.Wait();

        var pending = new List<WarmEntry>();
        lock (gate)
        {
            while (ready.TryDequeue(out var entry)) pending.Add(entry);
        }
        DeleteEntries(pending);

        // Only the unique child created by this instance is reclaimed. The base directory is left for other pools.
        if (poolRoot is not null) DeletePrivateRoot(poolRoot);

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

        var stale = new List<WarmEntry>();
        var head = store.Head(branch);
        lock (gate) KeepOnly(head, stale);
        DeleteEntries(stale);

        int builtNow = 0;
        int evictedNow = stale.Count;
        while (builtNow < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (ready.Count >= options.Capacity) break;
            }

            var path = Path.Combine(poolRoot, "entry-" + Guid.NewGuid().ToString("N"));
            try
            {
                // A pool entry has no resume record or permanent lease file. Adoption binds it under its final path.
                store.PrepareFork(head, path, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                DeleteOwned(path);
                throw;
            }
            catch
            {
                DeleteOwned(path);
                throw;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                DeleteOwned(path);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var latest = store.Head(branch);
            if (!latest.Equals(head))
            {
                if (DeleteOwned(path)) evictedNow++;

                // The baseline advanced while this entry was being built. Drop every older entry and stop refilling.
                var staleNow = new List<WarmEntry>();
                lock (gate) KeepOnly(latest, staleNow);
                DeleteEntries(staleNow);
                evictedNow += staleNow.Count;
                break;
            }

            bool keep;
            lock (gate)
            {
                keep = disposed == 0 && ready.Count < options.Capacity;
                if (keep) ready.Enqueue(new WarmEntry(path, head));
            }
            if (!keep)
            {
                DeleteOwned(path);
                break;
            }
            builtNow++;
            Interlocked.Increment(ref built);
        }

        // Concurrent build requests can overshoot the capacity by a small amount; trim deterministically.
        var excess = new List<WarmEntry>();
        lock (gate)
        {
            while (ready.Count > options.Capacity) excess.Add(ready.Dequeue());
        }
        DeleteEntries(excess);
        evictedNow += excess.Count;

        return new WarmPoolReport(builtNow, evictedNow, ReadyCount, Skipped: false, Reason: null);
    }

    private WarmLease? Adopt(WarmEntry entry, string destination, CancellationToken cancellationToken)
    {
        if (!SameVolume(entry.Path, Path.GetDirectoryName(destination)!))
        {
            DeleteEntries([entry]);
            return null;
        }

        try
        {
            Directory.Move(entry.Path, destination);
        }
        catch (IOException)
        {
            DeleteEntries([entry]);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            DeleteEntries([entry]);
            return null;
        }

        try
        {
            if (options.RebaseLinksAfterMove)
                ReFS.RebaseLinksAfterMove(destination, entry.Path, cancellationToken);
            var workspace = store.AdoptPrepared(branch, destination, entry.Baseline, cancellationToken);
            return new WarmLease(workspace, destination, fromWarmPool: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException or OperationCanceledException)
        {
            // The moved directory is a private copy prepared by this pool and the destination did not exist.
            // Removing it keeps the failure atomic; the caller then gets a clean direct fork or a real error.
            TryDeleteDestination(destination);
            Interlocked.Increment(ref evicted);
            return null;
        }
    }

    private WarmEntry? TakeReady(GenerationId head, List<WarmEntry> stale)
    {
        WarmEntry? match = null;
        lock (gate)
        {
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
                    stale.Add(entry);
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

    private void ScheduleRefill()
    {
        if (!options.Enabled || options.Capacity == 0 || Volatile.Read(ref disposed) != 0) return;
        if (ReadyCount >= options.Capacity) return;
        if (Interlocked.CompareExchange(ref refilling, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var missing = options.Capacity - ReadyCount;
                if (missing > 0)
                    await WarmAsync(missing, lifetime.Token).ConfigureAwait(false);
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

    private void Enter()
    {
        lock (gate)
        {
            if (disposed != 0) throw new ObjectDisposedException(nameof(WarmPool));
            if (activeOperations++ == 0) idle.Reset();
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
            if (DeleteOwned(entry.Path)) removed++;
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

    private static void DeletePrivateRoot(string path)
    {
        try
        {
            ReFS.DeleteDirectory(path);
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

    private static bool SameVolume(string sourcePath, string destinationDirectory)
    {
        try
        {
            var from = ReFS.Probe(sourcePath);
            var to = ReFS.Probe(destinationDirectory);
            return from.VolumeId is null || to.VolumeId is null ||
                StringComparer.OrdinalIgnoreCase.Equals(from.VolumeId, to.VolumeId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            // Let Directory.Move decide; it reports a clear error when the rename cannot cross volumes.
            return true;
        }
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

    private readonly record struct WarmEntry(string Path, GenerationId Baseline);
}

/// <summary>
/// An owned lease on a workspace returned by <see cref="WarmPool.RentAsync(string, CancellationToken)"/>.
/// Disposing the lease only releases the workspace lease; the directory stays in place. Call
/// <see cref="Workspace.Destroy"/> explicitly when the tree is no longer needed.
/// </summary>
public sealed class WarmLease : IDisposable, IAsyncDisposable
{
    private Workspace? workspace;

    internal WarmLease(Workspace workspace, string destination, bool fromWarmPool)
    {
        this.workspace = workspace;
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
