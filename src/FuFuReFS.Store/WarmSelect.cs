namespace FuFuReFS.Store;

/// <summary>
/// Admission rule for repairing an idle entry in place instead of deleting it and cloning the head again.
/// </summary>
/// <remarks>
/// <para>
/// The entry ratio in <see cref="WarmPoolOptions.AdvanceRatio"/> counts entries. It over-rejects a tree whose
/// entries are very uneven: when one large file dominates a tree of many tiny ones, replacing a handful of the
/// tiny files is a few kilobytes of work, yet the entry ratio can call it too expensive and force a full rebuild
/// of every entry. The byte budget covers exactly that case: a repair may exceed the entry ratio when the bytes
/// it deletes and rewrites stay inside <see cref="WarmPoolOptions.RepairByteRatio"/> of the entry.
/// </para>
/// <para>
/// Every decision here is only an optimization hint. The strict identity, journal and content proof inside the
/// repair still decides whether a tree may be delivered, and a rejected entry is deleted exactly as before.
/// </para>
/// </remarks>
internal static class WarmRepairBudget
{
    /// <summary>
    /// A byte-cheap repair never replaces more than half of the entries of the new head. Without that cap a mass
    /// rewrite of tiny files would chase the head entry by entry instead of rebuilding the tree once.
    /// </summary>
    internal const double MaxIncrementalEntries = 0.5;

    /// <summary>
    /// True when <paramref name="changed"/> entries, or <paramref name="changedBytes"/> read and written bytes,
    /// fit the pool budget. <paramref name="relaxed"/> is set when the entry ratio alone would have rejected the
    /// repair and only the byte budget allows it.
    /// </summary>
    internal static bool InPlace(int changed, int total, long changedBytes, long totalBytes, double ratio, double byteRatio,
        out bool relaxed)
    {
        relaxed = false;
        if (changed <= total * ratio) return true;
        // A repair that rewrites more than half of the entries pays for both trees; rebuilding is cheaper.
        if (byteRatio <= 0 || totalBytes <= 0 || changed > total * MaxIncrementalEntries) return false;
        relaxed = changedBytes <= totalBytes * byteRatio;
        return relaxed;
    }
}

public sealed partial class WarmPool
{
    /// <summary>How many stale idle entries one rent may try before it falls back to a direct fork.</summary>
    private const int MaxRepairAttempts = 3;

    private long epochCounter;
    private long incrementalRepairs;

    /// <summary>
    /// Hands out the next baseline stamp. A branch head only moves forward, so an entry stamped later reached its
    /// baseline later and therefore carries a smaller generation delta to the head. The stamp needs no manifest
    /// read, unlike an exact chain depth or change count, and it is only ever used to order repair attempts.
    /// </summary>
    private long NextEpoch() => Interlocked.Increment(ref epochCounter);

    /// <summary>
    /// Removes the stale idle entry closest to <paramref name="head"/> and counts it as in flight. Entries that
    /// already match the head stay idle and keep their place. Selection is best-first: the entry the pool brought
    /// to a baseline most recently needs the fewest changes and is the most likely to fit the repair budget, so a
    /// rent does not spend its single build slot on a tree that fell several generations behind while another
    /// idle tree is one small delta from the head. Runs under the pool gate.
    /// </summary>
    private bool TryTakeNearestStale(GenerationId head, out WarmEntry nearest)
    {
        nearest = default;
        bool found = false;
        var deferred = new List<WarmEntry>();
        var count = ready.Count;
        for (int i = 0; i < count && ready.TryDequeue(out var entry); i++)
        {
            if (entry.Baseline.Equals(head))
            {
                ready.Enqueue(entry);
                continue;
            }
            if (!found || entry.Epoch > nearest.Epoch)
            {
                if (found) deferred.Add(nearest);
                nearest = entry;
                found = true;
            }
            else deferred.Add(entry);
        }
        foreach (var entry in deferred) ready.Enqueue(entry);
        if (found) advancing++;
        return found;
    }

    /// <summary>
    /// Rolls the closest stale idle entry forward inside the caller's build slot, falling back to the next closest
    /// entry when the first cannot be repaired. Only entries that neither fail nor fall outside the repair budget
    /// are handed back to the idle queue; every other candidate is deleted and counted exactly like a single
    /// reconciliation would, so a rent never leaves a partly updated tree behind. The caller settles nothing.
    /// </summary>
    private bool ReconcileNearest(CancellationToken cancellationToken, ref int advancedNow, ref int evictedNow)
    {
        for (int attempt = 0; attempt < MaxRepairAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var head = store.Head(branch);
            WarmEntry candidate;
            lock (gate)
            {
                if (!TryTakeNearestStale(head, out candidate)) return false;
            }
            bool settled = false;
            try
            {
                var result = RollForward(candidate, cancellationToken);
                if (result.Outcome == RollOutcome.Rolled)
                {
                    advancedNow++;
                    Interlocked.Increment(ref advanced);
                    if (Settle(result.Entry, keep: true)) evictedNow++;
                    settled = true;
                    return true;
                }
                // A cancelled or failed entry cannot be trusted and one that fell outside the budget is cheaper
                // to rebuild than to patch, so both are dropped and the next closest entry is tried instead.
                if (result.Outcome != RollOutcome.Discarded) Interlocked.Increment(ref advanceFailed);
                if (Settle(candidate, keep: false)) evictedNow++;
                settled = true;
                if (result.Outcome == RollOutcome.Cancelled) cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                // An unexpected failure leaves a partly updated tree, so that entry is dropped and nothing else
                // is attempted. Cancellation was already rethrown above; every other path settled its entry.
                if (!settled)
                {
                    Interlocked.Increment(ref advanceFailed);
                    Settle(candidate, keep: false);
                }
            }
        }
        return false;
    }
}
