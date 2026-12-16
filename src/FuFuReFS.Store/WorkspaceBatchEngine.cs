using System.Diagnostics;

namespace FuFuReFS.Store;

/// <summary>
/// A batch of independent logical branches over one fixed source generation, driven phase by phase.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership.</b> The batch owns exactly what it created: one unique child directory below
/// <see cref="WorkspaceBatchOptions.Directory"/>, one logical branch per item, one anchor branch that keeps the pinned
/// source generation collectable-safe, and, while an item is materialized, one workspace lease. Every work directory is
/// created below the batch directory and every branch name is verified free before anything exists, so a rejected
/// batch creates nothing and a released batch never touches a directory, a branch or a generation it did not create.
/// </para>
/// <para>
/// <b>One phase at a time.</b> A phase owns every lease of the batch, so a second phase, a concurrent
/// <see cref="RunAsync"/> or <see cref="Dispose"/> is refused with <see cref="InvalidOperationException"/> instead of
/// waiting or racing. That includes a callback that disposes its own batch: the callback runs inside a phase, so the
/// call is refused and the phase keeps its leases. Nothing here blocks on another batch operation, so a refusal can
/// never deadlock; a phase that is refused throws from the returned task, and <see cref="Dispose"/> throws directly.
/// </para>
/// <para>
/// <b>Phases.</b> <see cref="BranchAsync"/> creates the branches at the pinned <see cref="Source"/>;
/// <see cref="PlanAsync"/> replays the shared plan into every branch; <see cref="ForkAsync"/> materializes one
/// workspace per item; <see cref="EditAsync"/> hands each workspace to the caller; <see cref="CheckpointAsync"/>
/// checkpoints each workspace; <see cref="ReleaseAsync"/> destroys the lease and, when configured, retires the branch.
/// <see cref="RunAsync"/> runs that sequence and always ends with a release.
/// </para>
/// <para>
/// <b>Scheduling.</b> The default adaptive width grows when waiting on storage and shrinks under CPU pressure.
/// Disable <see cref="WorkspaceBatchOptions.AdaptiveParallelism"/> to fill every full round. <see cref="WorkspaceBatchOptions.MaxParallelism"/> is the hard
/// bound and every report records the width of every round.
/// </para>
/// <para>
/// <b>Failures and cancellation.</b> Items are independent: one failing item never fails its neighbours, and a
/// cancelled round skips the items it did not start without changing their stage. A lease is never lost: an item
/// publishes its lease the moment the fork returns, the release phase destroys each lease before disposing it, and
/// <see cref="RunAsync"/> releases with an uncancellable token even after a failed or cancelled phase. Releasing a
/// lease keeps the first error of the item and always disposes the handle. An item that was released is never
/// released again, so a branch or directory created later under the same name is not mistaken for the batch's own.
/// </para>
/// </remarks>
public sealed partial class WorkspaceBatch : IDisposable, IAsyncDisposable
{
    private readonly SnapshotStore store;
    private readonly WorkspaceBatchOptions options;
    private readonly WorkspaceBatchPlan? plan;
    private readonly WorkspaceBatchItem[] items;
    private readonly WorkspaceBatchScheduler scheduler;
    private readonly CancellationTokenSource lifetime = new();
    private int busy;
    private int disposed;
    private int anchorRetired;

    internal WorkspaceBatch(SnapshotStore store, WorkspaceBatchOptions options, WorkspaceBatchPlan? plan, GenerationId source,
        string name, string directory, string anchor, WorkspaceBatchItem[] items)
    {
        this.store = store;
        this.options = options;
        this.plan = plan;
        this.items = items;
        Source = source;
        Name = name;
        Directory = directory;
        Anchor = anchor;
        scheduler = new WorkspaceBatchScheduler(options.MaxParallelism, items.Length, options.AdaptiveParallelism);
    }

    /// <summary>Identifier of this batch, also the name of its private child directory.</summary>
    public string Name { get; }

    /// <summary>Private directory of this batch. Work directories exist only below it.</summary>
    public string Directory { get; }

    /// <summary>The one fixed source generation every branch of this batch started from. Kept alive by <see cref="Anchor"/>.</summary>
    public GenerationId Source { get; }

    /// <summary>
    /// Temporary branch created at <see cref="Source"/>. A branch head is a collection root, so this branch keeps the
    /// pinned generation and its data alive while the batch exists. It is retired by <see cref="Dispose"/>.
    /// </summary>
    public string Anchor { get; }

    /// <summary>The shared plan, or null when the batch was started without one.</summary>
    public WorkspaceBatchPlan? Plan => plan;

    /// <summary>All items, in index order.</summary>
    public IReadOnlyList<WorkspaceBatchItem> Items => items;

    /// <summary>Width the next round may use: the adaptive hint bounded by <see cref="WorkspaceBatchOptions.MaxParallelism"/>.</summary>
    public int Width => scheduler.Width;

    /// <summary>Creates the logical branch of every pending item at the fixed <see cref="Source"/> generation.</summary>
    public Task<WorkspaceBatchReport> BranchAsync(CancellationToken ct = default) => ExcludedAsync(PhaseBranchAsync, ct);

    /// <summary>
    /// Replays the shared plan into every branched item. Each item commits the same validated plan to its own branch,
    /// so every item advances exactly once and never rebases implicitly.
    /// </summary>
    public Task<WorkspaceBatchReport> PlanAsync(CancellationToken ct = default) => ExcludedAsync(PhasePlanAsync, ct);

    /// <summary>
    /// Materializes one workspace per item at that item's branch head. A lease whose base is not the head the batch
    /// expects is destroyed and fails only its own item; the lease of every other item stays untouched.
    /// </summary>
    public Task<WorkspaceBatchReport> ForkAsync(CancellationToken ct = default) => ExcludedAsync(PhaseForkAsync, ct);

    /// <summary>Runs one caller action per materialized item. The lease stays owned by the item.</summary>
    public Task<WorkspaceBatchReport> EditAsync(Func<WorkspaceBatchItem, CancellationToken, ValueTask> edit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return ExcludedAsync(token => PhaseEditAsync(edit, token), ct);
    }

    /// <summary>Checkpoints every materialized item and records its checkpoint on the item.</summary>
    public Task<WorkspaceBatchReport> CheckpointAsync(CommitMetadata? metadata = null, CancellationToken ct = default) =>
        ExcludedAsync(token => PhaseCheckpointAsync(metadata, token), ct);

    /// <summary>
    /// Destroys every remaining lease and disposes its handle, then retires the branch of each item when
    /// <see cref="WorkspaceBatchOptions.DeleteBranches"/> is set. A lease is disposed even when destroying the
    /// directory fails, destroying ignores cancellation so a cleanup cannot be interrupted halfway, and the branch of
    /// an item is deleted only while it still points at the batch head. Items already released are skipped: a branch
    /// or directory created later under the same name is not the batch's own.
    /// </summary>
    public Task<WorkspaceBatchReport> ReleaseAsync(CancellationToken ct = default) => ExcludedAsync(PhaseReleaseAsync, ct);

    /// <summary>
    /// Runs branch, plan, fork, edit, checkpoint and release as one exclusively owned sequence. The release phase
    /// always runs with an uncancellable token, so a failed or cancelled phase never leaves a lease or a work directory
    /// behind. A concurrent phase or <see cref="Dispose"/> is refused for the whole run.
    /// </summary>
    public async Task<IReadOnlyList<WorkspaceBatchReport>> RunAsync(Func<WorkspaceBatchItem, CancellationToken, ValueTask>? edit = null,
        CancellationToken ct = default)
    {
        EnterPhase();
        try
        {
            var reports = new List<WorkspaceBatchReport>();
            using var linked = LinkCancellation(ct, out var token);
            try
            {
                reports.Add(await PhaseBranchAsync(token).ConfigureAwait(false));
                if (plan != null) reports.Add(await PhasePlanAsync(token).ConfigureAwait(false));
                reports.Add(await PhaseForkAsync(token).ConfigureAwait(false));
                if (edit != null) reports.Add(await PhaseEditAsync(edit, token).ConfigureAwait(false));
                reports.Add(await PhaseCheckpointAsync(metadata: null, token).ConfigureAwait(false));
            }
            finally
            {
                reports.Add(await PhaseReleaseAsync(CancellationToken.None).ConfigureAwait(false));
            }
            return reports;
        }
        finally
        {
            ExitPhase();
        }
    }

    /// <summary>
    /// Releases every lease and branch this batch still owns, retires the anchor branch and removes the private
    /// directory. Items that already failed keep their error. Refused while a phase is still running, including from
    /// inside a callback: the running phase owns the leases it is using. Safe to call again after it succeeded.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A batch phase is still running. Dispose after every phase and callback has returned.");
        try
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel();
            foreach (var item in items)
            {
                // A released item already returned its lease and retired its branch. Everything created under that
                // name afterwards belongs to someone else, so a released item is never settled twice.
                if (item.Released) continue;
                if (item.TakeWorkspace() is { } workspace && !Release(workspace, CancellationToken.None, out var error))
                    item.Fail(error!);
                if (options.DeleteBranches && item.BranchHead != default)
                {
                    try { store.DeleteBranch(item.Branch, item.BranchHead); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { item.Fail(e); }
                }
                item.Released = true;
            }
            RetireAnchor();
            try
            {
                // Only a private directory this batch created, and only when it is already empty.
                if (System.IO.Directory.Exists(Directory) && !System.IO.Directory.EnumerateFileSystemEntries(Directory).Any())
                    System.IO.Directory.Delete(Directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            scheduler.Dispose();
            lifetime.Dispose();
        }
        finally
        {
            Volatile.Write(ref busy, 0);
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>Equivalent to <see cref="Dispose"/>; it refuses the same way while a phase is still running.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    // The anchor branch is the collection root of the pinned generation. Once the batch is disposed the store
    // manages the generation like any other, so the anchor is removed exactly once.
    private void RetireAnchor()
    {
        if (Anchor.Length == 0 || Interlocked.Exchange(ref anchorRetired, 1) != 0) return;
        try { store.DeleteBranch(Anchor, Source); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private async Task<WorkspaceBatchReport> ExcludedAsync(Func<CancellationToken, Task<WorkspaceBatchReport>> phase, CancellationToken ct)
    {
        EnterPhase();
        try { return await phase(ct).ConfigureAwait(false); }
        finally { ExitPhase(); }
    }

    /// <summary>
    /// Claims the batch for one phase. The claim is a single compare-and-set, so two callers can never both win and
    /// the loser is told immediately instead of waiting. Disposal is checked after the claim, which closes the race
    /// with a <see cref="Dispose"/> that finished just before.
    /// </summary>
    private void EnterPhase()
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw new InvalidOperationException("A batch phase is still running. Phases, RunAsync and Dispose are serialized.");
        if (Volatile.Read(ref disposed) != 0)
        {
            Volatile.Write(ref busy, 0);
            throw new ObjectDisposedException(nameof(WorkspaceBatch));
        }
    }

    private void ExitPhase() => Volatile.Write(ref busy, 0);

    private Task<WorkspaceBatchReport> PhaseBranchAsync(CancellationToken ct) =>
        PhaseAsync("branch", ct, item => item.State == WorkspaceBatchState.Pending && !item.Released, (item, token) =>
        {
            // A batch never adopts a branch it did not create: an existing name fails this item, and the store
            // refuses the write as well, so a racing creator cannot be overwritten either.
            if (store.TryHead(item.Branch, out _)) throw new IOException("The batch branch already exists: " + item.Branch);
            using var logical = store.CreateLogicalWorkspace(item.Branch, Source, token);
            item.Head = Source;
            item.BranchHead = Source;
            item.State = WorkspaceBatchState.Branched;
            return ValueTask.CompletedTask;
        });

    private Task<WorkspaceBatchReport> PhasePlanAsync(CancellationToken ct)
    {
        var shared = plan ?? throw new InvalidOperationException("This batch has no shared plan.");
        return PhaseAsync("plan", ct, item => item.State == WorkspaceBatchState.Branched && !item.Released, (item, token) =>
        {
            using var changes = store.BeginChanges(item.Branch, item.Head);
            changes.Metadata = options.Metadata;
            shared.Apply(changes);
            var result = changes.Commit(token);
            if (!result.Published)
                throw new IOException($"The shared plan did not publish on {item.Branch}; the branch head moved.");
            item.Head = result.Head;
            item.BranchHead = result.Head;
            item.State = WorkspaceBatchState.Planned;
            return ValueTask.CompletedTask;
        });
    }

    private Task<WorkspaceBatchReport> PhaseForkAsync(CancellationToken ct) =>
        PhaseAsync("fork", ct, item => item.State is WorkspaceBatchState.Branched or WorkspaceBatchState.Planned && !item.Released,
            (item, token) =>
            {
                var workspace = store.Fork(item.Branch, item.Path, token);
                if (workspace.Base != item.Head)
                {
                    Release(workspace, CancellationToken.None, out _);
                    throw new IOException($"The head of {item.Branch} moved before it was forked.");
                }
                item.Hold(workspace);
                item.State = WorkspaceBatchState.Forked;
                return ValueTask.CompletedTask;
            });

    private Task<WorkspaceBatchReport> PhaseEditAsync(Func<WorkspaceBatchItem, CancellationToken, ValueTask> edit, CancellationToken ct) =>
        PhaseAsync("edit", ct, item => item.State == WorkspaceBatchState.Forked && !item.Released, edit);

    private Task<WorkspaceBatchReport> PhaseCheckpointAsync(CommitMetadata? metadata, CancellationToken ct) =>
        PhaseAsync("checkpoint", ct, item => item.State == WorkspaceBatchState.Forked && !item.Released, (item, token) =>
        {
            var workspace = item.Workspace ?? throw new InvalidOperationException("The item holds no workspace lease.");
            var checkpoint = workspace.Checkpoint(token, metadata ?? options.Metadata);
            item.Checkpoint = checkpoint;
            item.Head = checkpoint.Id;
            item.State = WorkspaceBatchState.Checkpointed;
            return ValueTask.CompletedTask;
        });

    private Task<WorkspaceBatchReport> PhaseReleaseAsync(CancellationToken ct) =>
        PhaseAsync("release", ct, item => !item.Released, (item, _) =>
        {
            if (item.TakeWorkspace() is { } workspace && !Release(workspace, CancellationToken.None, out var error))
                item.Fail(error!);
            if (options.DeleteBranches && item.BranchHead != default)
            {
                try
                {
                    // Only the branch this item created, and only while it still points at our own head.
                    store.DeleteBranch(item.Branch, item.BranchHead);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    item.Fail(e);
                }
            }
            item.Released = true;
            return ValueTask.CompletedTask;
        });

    // One phase body: select the eligible items, run them in adaptive rounds and report every selected item.
    // The caller already owns the batch through EnterPhase.
    private async Task<WorkspaceBatchReport> PhaseAsync(string phase, CancellationToken ct, Func<WorkspaceBatchItem, bool> select,
        Func<WorkspaceBatchItem, CancellationToken, ValueTask> action)
    {
        var start = Stopwatch.GetTimestamp();
        var selected = new List<WorkspaceBatchItem>(items.Length);
        foreach (var item in items)
            if (select(item)) selected.Add(item);
        var widths = new List<int>();
        var results = new List<WorkspaceBatchItemResult>(selected.Count);
        bool cancelled = false;
        int next = 0;
        while (next < selected.Count)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                for (; next < selected.Count; next++)
                    results.Add(Snapshot(selected[next], failed: false, skipped: true, error: null));
                break;
            }
            int width = Math.Min(scheduler.Width, selected.Count - next);
            var round = new WorkspaceBatchItem[width];
            selected.CopyTo(next, round, 0, width);
            next += width;

            var cpu = scheduler.Cpu;
            var clock = Stopwatch.GetTimestamp();
            var outcomes = await Task.WhenAll(round.Select(item => RunItemAsync(item, ct, action))).ConfigureAwait(false);
            var wall = Stopwatch.GetElapsedTime(clock);
            var used = scheduler.Cpu - cpu;
            int completed = outcomes.Count(outcome => !outcome.Failed && !outcome.Skipped);
            if (outcomes.Any(outcome => outcome.Skipped)) cancelled = true;
            scheduler.Observe(widths, width, completed, wall, used);
            results.AddRange(outcomes);
        }
        return new WorkspaceBatchReport(phase, Stopwatch.GetElapsedTime(start), cancelled,
            results.Count(item => item.Skipped), widths, results);
    }

    private async Task<WorkspaceBatchItemResult> RunItemAsync(WorkspaceBatchItem item, CancellationToken ct,
        Func<WorkspaceBatchItem, CancellationToken, ValueTask> action)
    {
        if (ct.IsCancellationRequested) return Snapshot(item, failed: false, skipped: true, error: null);
        var start = Stopwatch.GetTimestamp();
        try
        {
            await Task.Run(async () => await action(item, ct).ConfigureAwait(false)).ConfigureAwait(false);
            item.Elapsed += Stopwatch.GetElapsedTime(start);
            return Snapshot(item, failed: false, skipped: false, error: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The work may or may not have started: the item is skipped, never half-reported as done.
            item.Elapsed += Stopwatch.GetElapsedTime(start);
            return Snapshot(item, failed: false, skipped: true, error: null);
        }
        catch (Exception e) when (IsItemFailure(e))
        {
            item.Elapsed += Stopwatch.GetElapsedTime(start);
            item.Fail(e);
            return Snapshot(item, failed: true, skipped: false, error: item.Error);
        }
    }

    private static WorkspaceBatchItemResult Snapshot(WorkspaceBatchItem item, bool failed, bool skipped, string? error) =>
        new(item.Index, item.Branch, item.State, item.Head, item.Checkpoint?.ChangedPaths ?? 0, item.Checkpoint?.Incremental ?? false,
            item.Released, failed, skipped, error, item.Elapsed);

    // Destroy first, dispose always: a lease that cannot be destroyed still must not stay open.
    private static bool Release(Workspace workspace, CancellationToken ct, out string? error)
    {
        error = null;
        try
        {
            workspace.Destroy(ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException
            or InvalidOperationException or ObjectDisposedException)
        {
            error = e.GetType().Name + ": " + e.Message;
        }
        finally
        {
            workspace.Dispose();
        }
        return error == null;
    }

    private static bool IsItemFailure(Exception e) =>
        e is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    // Enter keeps the lifetime source alive. Only a caller token needs a registration.
    private CancellationTokenSource? LinkCancellation(CancellationToken caller, out CancellationToken token)
    {
        token = lifetime.Token;
        if (!caller.CanBeCanceled) return null;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, token);
        token = linked.Token;
        return linked;
    }
}
