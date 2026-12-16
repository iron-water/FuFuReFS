namespace FuFuReFS.Store;

/// <summary>Predicted yield of one generation under a complete sweep: the bytes and entries collection
/// removes and the payload it keeps. Bytes are logical file lengths, not physical allocation on a CoW
/// volume. Retire means the whole directory goes, Expire means its data is marked reclaimed and Truncate
/// means its manifest is rewritten, so only metadata and inherited bytes stay readable.</summary>
public sealed record GcProjection(
    GenerationId Id,
    long StoredBytes,
    long ReclaimableBytes,
    int Deletes,
    bool Retire,
    bool Expire,
    bool Truncate)
{
    /// <summary>Bytes this generation keeps after a complete sweep.</summary>
    public long RetainedBytes => StoredBytes - ReclaimableBytes;
}

/// <summary>Predicted yield of one bounded batch, in sweep order.</summary>
public sealed record GcBatchYield(int Deletes, long Bytes, long RemainingBytes)
{
    public int RetentionSteps { get; init; }
}

/// <summary>Dry-run prediction of a complete sweep. Branch heads, pins, workspace bindings, the closed
/// workspace rule, retention age, history truncation and sweep order are exactly those of CollectGarbage,
/// with the same exclusive GC lock but no changes to roots or payloads. The byte totals describe a sweep without
/// per-call limits; TargetBytes only answers the byte budget questions. Generations follows sweep order and
/// appends the generations that keep everything in identifier order. Rewritten manifests and new expiration
/// markers are not predicted, and every number is a snapshot: a concurrent checkpoint, pin or binding change
/// invalidates it.</summary>
public sealed record GcForecast(
    long StoredBytes,
    long ReclaimableBytes,
    long RemainingBytes,
    long TargetBytes,
    bool OverBudget,
    int ExpiringSnapshots,
    int TruncatingSnapshots,
    IReadOnlyList<GcProjection> Generations)
{
    /// <summary>Bytes that must be reclaimed for the store to fit the target; zero when it already fits.</summary>
    public long ExcessBytes => TargetBytes > 0 && StoredBytes > TargetBytes ? StoredBytes - TargetBytes : 0;
    /// <summary>Bytes still over the target after a complete sweep; zero when a sweep can meet the target.</summary>
    public long ShortfallBytes => OverBudget ? RemainingBytes - TargetBytes : 0;

    public int InactiveBindings { get; init; }
    internal IReadOnlyList<long> OrderedSizes { get; init; } = [];

    /// <summary>Predict the batches that repeated CollectGarbage calls with this byte target and the supplied
    /// count and byte limits perform, in sweep order. A batch always takes at least one entry and ends at the
    /// target or once a limit is reached. Time budgets, expiration markers and truncated manifests are not
    /// predicted, and zero limits mean unbounded.</summary>
    public IReadOnlyList<GcBatchYield> PlanBatches(int maxDeletes, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDeletes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var batches = new List<GcBatchYield>();
        long remaining = StoredBytes;
        int index = 0;
        int retention = InactiveBindings + ExpiringSnapshots + TruncatingSnapshots;
        while ((retention > 0 || index < OrderedSizes.Count) && (TargetBytes <= 0 || remaining > TargetBytes))
        {
            int steps = maxDeletes > 0 ? Math.Min(maxDeletes, retention) : retention;
            retention -= steps;
            int deletes = 0;
            long bytes = 0;
            while (index < OrderedSizes.Count && (TargetBytes <= 0 || remaining > TargetBytes) &&
                (maxDeletes <= 0 || steps + deletes < maxDeletes) && (maxBytes <= 0 || bytes < maxBytes))
            {
                long size = OrderedSizes[index++];
                bytes += size;
                deletes++;
                remaining -= size;
            }
            batches.Add(new(deletes, bytes, remaining) { RetentionSteps = steps });
        }
        return batches;
    }
}

public sealed partial class SnapshotStore
{
    /// <summary>Predict a complete sweep under the supplied retention rules without changing the store.
    /// The scan is the one a dry run performs. Per-call limits and DryRun are ignored because the forecast
    /// describes an unlimited sweep.</summary>
    public GcForecast ForecastGarbage(GcOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        CheckGcOptions(options);
        // Fence ongoing publication and staging so a building directory cannot be counted as garbage.
        using var access = Enter(ct, exclusive: true);
        var live = Trace(options, ct);
        var (total, sizes, candidates) = ScanGarbage(live, options, DateTime.UtcNow, ct);
        var ordered = SweepOrder(candidates);
        var expire = live.Expire.ToHashSet();
        var truncate = live.Cut.Select(c => c.Id).ToHashSet();
        var totals = new Dictionary<GenerationId, (long Bytes, int Deletes, bool Retire)>();
        var order = new List<GenerationId>(sizes.Count);
        foreach (var entry in ordered)
        {
            if (!totals.TryGetValue(entry.Id, out var sum)) order.Add(entry.Id);
            totals[entry.Id] = (sum.Bytes + entry.Size, sum.Deletes + 1, sum.Retire | entry.Directory);
        }
        // Generations without reclaimable entries follow in identifier order so every generation is reported.
        foreach (var id in sizes.Keys.OrderBy(x => x.Value, StringComparer.Ordinal))
            if (!totals.ContainsKey(id)) order.Add(id);
        long reclaimable = 0;
        foreach (var entry in ordered) reclaimable += entry.Size;
        var projections = new GcProjection[order.Count];
        for (int i = 0; i < order.Count; i++)
        {
            var id = order[i];
            var sum = totals.GetValueOrDefault(id);
            projections[i] = new(id, sizes.GetValueOrDefault(id), sum.Bytes, sum.Deletes, sum.Retire,
                expire.Contains(id), truncate.Contains(id));
        }
        long remaining = total - reclaimable;
        return new GcForecast(total, reclaimable, remaining, options.BudgetBytes,
            options.BudgetBytes > 0 && remaining > options.BudgetBytes, expire.Count, truncate.Count, projections)
        {
            InactiveBindings = live.Inactive.Count,
            OrderedSizes = ordered.Select(e => e.Size).ToArray()
        };
    }
}
