using FuFuReFS.Store;

internal static class BudgetChecks
{
    private sealed record Case(SnapshotStore Store, string Db, GcForecast Forecast, List<GenerationId> Retired);

    internal static async Task Run(string root, bool native)
    {
        ForecastAndSweep(Path.Combine(root, "forecast"));
        Batched(Path.Combine(root, "batches"));
        Limited(Path.Combine(root, "limited"));
        await Deferred(Path.Combine(root, "deferred"));
    }

    // Forecast, dry run and a full sweep agree, and every existing retention root keeps its data.
    private static void ForecastAndSweep(string root)
    {
        Directory.CreateDirectory(root);
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", NewSource(root, "source", 2));
        var dead = new List<GenerationId>();
        foreach (string name in new[] { "dead-a", "dead-b" })
        {
            var ws = store.Fork(seed, Path.Combine(root, name));
            File.WriteAllText(Path.Combine(ws.Root, "f0"), "discarded-" + name);
            dead.Add(ws.Checkpoint().Id);
            File.WriteAllText(Path.Combine(ws.Root, "f1"), "discarded-two-" + name);
            dead.Add(ws.Checkpoint().Id);
            ws.Destroy();
        }
        GenerationId kept;
        using (var open = store.Fork(seed, Path.Combine(root, "kept")))
        {
            File.WriteAllText(Path.Combine(open.Root, "f1"), "kept-bytes");
            kept = open.Checkpoint().Id;
        }
        long stored = Stored(db);
        // A closed binding stays a retention root until the caller opts out of keeping closed workspaces.
        var closedKept = store.ForecastGarbage();
        var closedDropped = store.ForecastGarbage(new GcOptions { KeepClosedWorkspaces = false });
        Check(closedKept.StoredBytes == stored && closedKept.RemainingBytes == stored - closedKept.ReclaimableBytes &&
            closedKept.TargetBytes == 0 && !closedKept.OverBudget && closedKept.ExcessBytes == 0 &&
            closedKept.ShortfallBytes == 0, "forecast totals describe the stored generation bytes");
        Check(closedKept.ReclaimableBytes > 0 && closedDropped.ReclaimableBytes > closedKept.ReclaimableBytes,
            "closed workspaces protect their generations until the caller opts out");
        Check(closedKept.Generations.Count == dead.Count + 2 &&
            closedKept.Generations.Where(p => p.Retire).Select(p => p.Id).OrderBy(x => x.Value, StringComparer.Ordinal)
                .SequenceEqual(dead.OrderBy(x => x.Value, StringComparer.Ordinal)),
            "only unreferenced generations are predicted to retire");
        var seedRow = closedKept.Generations.Single(p => p.Id == seed);
        var keptRow = closedKept.Generations.Single(p => p.Id == kept);
        Check(seedRow is { Retire: false, ReclaimableBytes: 0, Deletes: 0, RetainedBytes: > 0 } &&
            seedRow.RetainedBytes == seedRow.StoredBytes &&
            keptRow is { Retire: false, ReclaimableBytes: 0, Expire: false, Truncate: false } &&
            closedDropped.Generations.Single(p => p.Id == kept).Retire &&
            closedKept.Generations.Sum(p => p.StoredBytes) == stored &&
            closedKept.Generations.Sum(p => p.ReclaimableBytes) == closedKept.ReclaimableBytes &&
            closedKept.Generations.Sum(p => p.Deletes) == dead.Count,
            "per-generation projections sum to the forecast and mark the retired directories");
        var beforeRetention = store.InspectRetention();
        var before = Stored(db);
        var bindings = Directory.GetFiles(Path.Combine(db, "workspaces")).Order(StringComparer.Ordinal).ToArray();
        var forecast = closedDropped;
        Check(Stored(db) == before && store.InspectRetention().Generations.Count == beforeRetention.Generations.Count &&
            store.InspectRetention().Workspaces.Count == beforeRetention.Workspaces.Count &&
            Directory.GetFiles(Path.Combine(db, "workspaces")).Order(StringComparer.Ordinal).SequenceEqual(bindings) &&
            beforeRetention.Issues.Count == 0 && store.InspectRecovery().NeedsAttention == false &&
            dead.All(id => !store.GetRevision(id).DataReclaimed),
            "forecast writes nothing, takes no lease and changes no root");
        var dry = store.CollectGarbage(new GcOptions { DryRun = true, KeepClosedWorkspaces = false });
        Check(dry.ReclaimedBytes == forecast.ReclaimableBytes && dry.RemainingBytes == forecast.RemainingBytes &&
            dry.Deleted == dead.Count + 1 && dry.Removed == dead.Count + 1 && dry.Complete &&
            dry.PendingDeletes == 0 && dry.PendingBytes == 0 && dry.OverBudget == false,
            "a dry run reproduces the forecast counts and bytes");
        Check(Stored(db) == before && store.ListWorkspaces().Count == 1 &&
            Directory.GetFiles(Path.Combine(db, "workspaces")).Order(StringComparer.Ordinal).SequenceEqual(bindings) &&
            dead.All(id => !store.GetRevision(id).DataReclaimed),
            "a dry run deletes no payload, creates no lease and unlinks no binding");
        // A pin replaces the removed binding as the retention root for the same generation.
        store.Pin(kept);
        var pinned = store.ForecastGarbage(new GcOptions { KeepClosedWorkspaces = false });
        Check(pinned.ReclaimableBytes == closedKept.ReclaimableBytes &&
            pinned.Generations.Single(p => p.Id == kept).ReclaimableBytes == 0, "a pin keeps a closed generation");
        var full = store.CollectGarbage(new GcOptions { KeepClosedWorkspaces = false });
        Check(full.Removed == dead.Count && full.Deleted == dead.Count && full.Complete && full.PendingDeletes == 0 &&
            full.ReclaimedBytes == pinned.ReclaimableBytes && full.OverBudget == false,
            "collection retires exactly the predicted generations");
        Check(Stored(db) == pinned.RemainingBytes && full.RemainingBytes == Stored(db) &&
            store.ListWorkspaces().Count == 0, "remaining accounting matches the bytes left on disk");
        using (var reader = new StreamReader(store.OpenRead(kept, "f1")))
            Check(reader.ReadToEnd() == "kept-bytes", "a pinned closed generation stays readable");
        using (var reader = new StreamReader(store.OpenRead(store.Head("main"), "f0")))
            Check(reader.ReadToEnd() == new string('a', 40), "the branch head keeps its payload");
        store.Unpin(kept);
        var last = store.CollectGarbage();
        Check(last.Removed == 1 && last.Deleted == 1 && last.Complete && last.RemainingBytes == Stored(db) &&
            !Directory.Exists(Path.Combine(db, "generations", kept.Value)) && store.CheckIntegrity().Healthy,
            "unpinning releases the generation and leaves a healthy store");
        // MinimumAge keeps fresh generations until the window passes; limits never override retention age.
        var fresh = store.Fork(seed, Path.Combine(root, "fresh"));
        File.WriteAllText(Path.Combine(fresh.Root, "f0"), "fresh-bytes");
        var freshId = fresh.Checkpoint().Id;
        fresh.Destroy();
        var aged = store.ForecastGarbage(new GcOptions { MinimumAge = TimeSpan.FromHours(1) });
        var held = store.CollectGarbage(new GcOptions { MinimumAge = TimeSpan.FromHours(1), MaxDeletes = 1 });
        Check(aged.ReclaimableBytes == 0 && aged.Generations.Single(p => p.Id == freshId) is { Retire: false, ReclaimableBytes: 0 } &&
            held is { Removed: 0, Deleted: 0, ReclaimedBytes: 0, Complete: true } &&
            Directory.Exists(Path.Combine(db, "generations", freshId.Value)),
            "MinimumAge protects a fresh unreferenced generation");
        var released = store.CollectGarbage(new GcOptions { MaxDeletes = 1 });
        Check(released.Removed == 1 && released.Complete &&
            !Directory.Exists(Path.Combine(db, "generations", freshId.Value)), "the same generation is collected once it is old enough");
    }

    // Count, byte and time limits slice one sweep into resumable batches that match the forecast plan.
    private static void Batched(string root)
    {
        var count = Fixture(root, "count", 4);
        var plan = count.Forecast.PlanBatches(1, 0);
        Check(plan.Count == 4 && plan.Sum(b => b.Deletes) == 4 && plan[^1].RemainingBytes == count.Forecast.RemainingBytes &&
            plan.Select(b => b.RemainingBytes).SequenceEqual(plan.Select(b => b.RemainingBytes).OrderDescending()) &&
            count.Forecast.PlanBatches(0, 0).Count == 1, "the plan predicts one entry per count-limited batch");
        var limit = new GcOptions { MaxDeletes = 1 };
        var batches = new List<GcBatchYield>();
        bool bounded = true;
        var report = count.Store.CollectGarbage(limit);
        for (int guard = 0; guard < 32; guard++)
        {
            batches.Add(new GcBatchYield(report.Deleted, report.ReclaimedBytes, report.RemainingBytes));
            bounded &= report.Deleted <= limit.MaxDeletes && (report.Complete || report.PendingDeletes > 0 && report.PendingBytes > 0);
            if (report.Complete) break;
            report = count.Store.CollectGarbage(limit);
        }
        Check(bounded, "a count-limited batch never deletes more than its limit");
        Check(batches.SequenceEqual(plan), "every count-limited batch yields what the plan predicted");
        Check(report.Complete && report.PendingDeletes == 0 && report.PendingBytes == 0 &&
            Stored(count.Db) == count.Forecast.RemainingBytes && report.RemainingBytes == Stored(count.Db),
            "count-limited batches converge on the forecast remaining bytes");

        var bytes = Fixture(root, "bytes", 3);
        var byteLimit = new GcOptions { MaxReclaimedBytes = 1 };
        var bytePlan = bytes.Forecast.PlanBatches(0, 1);
        var byteBatches = new List<GcBatchYield>();
        var byteReport = bytes.Store.CollectGarbage(byteLimit);
        for (int guard = 0; guard < 32; guard++)
        {
            byteBatches.Add(new GcBatchYield(byteReport.Deleted, byteReport.ReclaimedBytes, byteReport.RemainingBytes));
            if (byteReport.Complete) break;
            byteReport = bytes.Store.CollectGarbage(byteLimit);
        }
        Check(byteBatches.Count == 3 && byteBatches.All(b => b.Deletes == 1) && byteBatches.SequenceEqual(bytePlan) &&
            byteReport.Complete && byteBatches.Sum(b => b.Bytes) == bytes.Forecast.ReclaimableBytes &&
            Stored(bytes.Db) == bytes.Forecast.RemainingBytes,
            "a byte-limited batch reclaims one entry and resumes");

        var time = Fixture(root, "time", 3);
        var timed = new List<GcReport>();
        for (int guard = 0; guard < 32; guard++)
        {
            var slice = time.Store.CollectGarbage(new GcOptions { TimeBudget = TimeSpan.FromTicks(1) });
            timed.Add(slice);
            if (slice.Complete) break;
        }
        Check(timed.All(r => r.Deleted >= 1) && timed.SkipLast(1).All(r => !r.Complete) && timed[^1].Complete &&
            timed.Take(timed.Count - 1).All(r => r.PendingDeletes > 0) && timed.Sum(r => r.Deleted) == 3 &&
            Stored(time.Db) == time.Forecast.RemainingBytes,
            "a time-limited batch always settles one entry and resumes");

        // A dry-run batch previews exactly the next real batch, so each slice can be planned before it runs.
        var preview = Fixture(root, "preview", 3);
        var previewPlan = preview.Forecast.PlanBatches(1, 0);
        var dry = preview.Store.CollectGarbage(new GcOptions { DryRun = true, MaxDeletes = 1 });
        Check(dry is { Deleted: 1, Removed: 1, Complete: false, PendingDeletes: 2 } &&
            dry.ReclaimedBytes == previewPlan[0].Bytes && dry.RemainingBytes == previewPlan[0].RemainingBytes &&
            Stored(preview.Db) == preview.Forecast.StoredBytes,
            "a dry-run batch previews one real batch");
        var real = preview.Store.CollectGarbage(new GcOptions { MaxDeletes = 1 });
        Check(real.Deleted == dry.Deleted && real.Removed == dry.Removed && real.ReclaimedBytes == dry.ReclaimedBytes &&
            real.RemainingBytes == dry.RemainingBytes && real.PendingDeletes == dry.PendingDeletes &&
            real.PendingBytes == dry.PendingBytes && Stored(preview.Db) == preview.Forecast.StoredBytes - real.ReclaimedBytes,
            "the real batch equals its dry-run preview");

        // An interrupted session leaves no recovery work; another store instance finishes it.
        var interrupted = Fixture(root, "interrupt", 4);
        var first = interrupted.Store.CollectGarbage(new GcOptions { MaxDeletes = 1 });
        var reopened = SnapshotStore.Open(interrupted.Db);
        var resumed = reopened.CollectGarbage();
        Check(first is { Deleted: 1, Complete: false, PendingDeletes: 3 } && resumed is { Deleted: 3, Complete: true } &&
            Stored(interrupted.Db) == interrupted.Forecast.RemainingBytes,
            "an interrupted batch sweep resumes from another store instance");
        Check(reopened.InspectRecovery().NeedsAttention == false && reopened.InspectRetention().Issues.Count == 0 &&
            reopened.CheckIntegrity().Healthy, "an interrupted sweep leaves no recovery work and a healthy store");
        using (var reader = new StreamReader(reopened.OpenRead(reopened.Head("main"), "f0")))
            Check(reader.ReadToEnd() == new string('a', 40), "the branch head survives an interrupted sweep");
    }

    // A byte target stops the sweep early, keeps the remaining eligible work and reports shortfalls.
    private static void Limited(string root)
    {
        var budget = Fixture(root, "budget", 4);
        var forecast = budget.Forecast;
        long target = forecast.RemainingBytes + forecast.ReclaimableBytes / 3;
        var budgeted = budget.Store.ForecastGarbage(new GcOptions { BudgetBytes = target });
        Check(!budgeted.OverBudget && budgeted.ShortfallBytes == 0 && budgeted.TargetBytes == target &&
            budgeted.ExcessBytes == forecast.StoredBytes - target && budgeted.RemainingBytes <= target &&
            budgeted.PlanBatches(0, 0).Count == 1,
            "the forecast answers whether the byte target is reachable");
        var plan = budgeted.PlanBatches(1, 0);
        var options = new GcOptions { BudgetBytes = target, MaxDeletes = 1 };
        var batches = new List<GcBatchYield>();
        bool bounded = true;
        var report = budget.Store.CollectGarbage(options);
        for (int guard = 0; guard < 32; guard++)
        {
            if (report.Deleted > 0) batches.Add(new GcBatchYield(report.Deleted, report.ReclaimedBytes, report.RemainingBytes));
            bounded &= report.Deleted <= options.MaxDeletes && (report.Complete || report.PendingDeletes > 0);
            if (report.Complete) break;
            report = budget.Store.CollectGarbage(options);
        }
        Check(bounded && report.Complete && !report.OverBudget && report.RemainingBytes <= target &&
            report.PendingDeletes > 0 && report.PendingBytes > 0 && Stored(budget.Db) == report.RemainingBytes,
            "budgeted batches stop at the target and leave the remaining entries for later");
        Check(batches.SequenceEqual(plan), "the budget plan predicts every batch up to the target");
        var unreachable = budget.Store.ForecastGarbage(new GcOptions { BudgetBytes = 1 });
        Check(unreachable.OverBudget && unreachable.ShortfallBytes == unreachable.RemainingBytes - 1 &&
            unreachable.ExcessBytes == unreachable.StoredBytes - 1 &&
            unreachable.RemainingBytes == forecast.RemainingBytes, "an unreachable target reports its shortfall");
        var drained = budget.Store.CollectGarbage(new GcOptions { BudgetBytes = 1 });
        Check(drained.Complete && drained.OverBudget && drained.PendingDeletes == 0 && drained.Deleted == report.PendingDeletes &&
            drained.RemainingBytes == forecast.RemainingBytes && Stored(budget.Db) == forecast.RemainingBytes,
            "an unreachable target still sweeps everything it can");
        var inside = Fixture(root, "inside", 2);
        var fits = inside.Store.ForecastGarbage(new GcOptions { BudgetBytes = inside.Forecast.StoredBytes });
        Check(!fits.OverBudget && fits.ExcessBytes == 0 && fits.PlanBatches(1, 0).Count == 0,
            "a store within budget plans no batch");
        var idle = inside.Store.CollectGarbage(new GcOptions { BudgetBytes = inside.Forecast.StoredBytes });
        Check(idle is { Removed: 0, Deleted: 0, ReclaimedBytes: 0, Complete: true } &&
            idle.PendingDeletes == 2 && idle.PendingBytes == inside.Forecast.ReclaimableBytes &&
            idle.RemainingBytes == inside.Forecast.StoredBytes && Stored(inside.Db) == inside.Forecast.StoredBytes,
            "a store within budget keeps its eligible entries and reports them as pending");

        // Expiration markers and manifest truncation also honor per-call limits.
        string db = Path.Combine(root, "chain");
        var chain = SnapshotStore.Open(db);
        var first = chain.Initialize("main", NewSource(root, "chain-source", 3));
        var ids = new List<GenerationId> { first };
        var workspace = chain.Fork("main", Path.Combine(root, "chain-work"));
        bool published = true;
        for (int i = 0; i < 4; i++)
        {
            File.WriteAllText(Path.Combine(workspace.Root, "f0"), "chain-" + i);
            ids.Add(workspace.Checkpoint().Id);
            var result = chain.Publish(workspace, "main", chain.Head("main"));
            published &= result.Published && result.Head == ids[^1];
        }
        workspace.Destroy();
        Check(published && chain.Head("main") == ids[^1], "the chain publishes one head per checkpoint");
        var chainForecast = chain.ForecastGarbage(new GcOptions { KeepLast = 1 });
        Check(chainForecast.ExpiringSnapshots == 4 && chainForecast.ReclaimableBytes > 0 &&
            chainForecast.Generations.Count(p => p.Expire) == 4 &&
            chainForecast.Generations.Single(p => p.Id == ids[^1]) is { Expire: false, Retire: false },
            "the chain forecast predicts expiration of every generation behind the head");
        var expirePreview = chain.CollectGarbage(new GcOptions { KeepLast = 1, MaxDeletes = 1, DryRun = true });
        Check(expirePreview is { ExpiredSnapshots: 1, PendingRetentionSteps: 3, Deleted: 0, Complete: false } &&
            chainForecast.PlanBatches(1, 0).Take(4).All(b => b is { RetentionSteps: 1, Deletes: 0 }) &&
            ids.All(id => !chain.GetRevision(id).DataReclaimed), "one-step expiration preview defers payloads and leaves roots intact");
        int expired = 0, deleted = 0;
        bool finished = false;
        long remaining = 0;
        for (int guard = 0; guard < 32 && !finished; guard++)
        {
            var slice = chain.CollectGarbage(new GcOptions { KeepLast = 1, MaxDeletes = 1, TimeBudget = TimeSpan.FromTicks(1) });
            expired += slice.ExpiredSnapshots;
            deleted += slice.Deleted;
            remaining = slice.RemainingBytes;
            finished = slice.Complete;
            if (slice is { Deleted: 0, ExpiredSnapshots: 0, Complete: false })
                throw new InvalidOperationException("a limited collection batch made no progress");
        }
        Check(finished && expired == chainForecast.ExpiringSnapshots && deleted == 4 &&
            ids.Take(4).All(id => chain.GetRevision(id).DataReclaimed) && !chain.GetRevision(ids[4]).DataReclaimed,
            "limited batches expire every old generation exactly once");
        Check(remaining == Stored(db) && remaining >= chainForecast.RemainingBytes && chain.CheckIntegrity().Healthy,
            "limited expiration accounts the new markers in the remaining bytes");
        var truncating = chain.ForecastGarbage(new GcOptions { CurrentOnly = true });
        Check(truncating.TruncatingSnapshots == 1 && truncating.ExpiringSnapshots == 0 &&
            truncating.Generations.Single(p => p.Id == ids[^1]).Truncate,
            "the current-only forecast predicts one truncated manifest");
        using (chain.Fork(ids[^1], Path.Combine(root, "inactive-a"))) { }
        using (chain.Fork(ids[^1], Path.Combine(root, "inactive-b"))) { }
        var trim = new GcOptions { KeepClosedWorkspaces = false, CurrentOnly = true, MaxDeletes = 1 };
        var alreadyFits = chain.CollectGarbage(trim with { BudgetBytes = Stored(db) });
        Check(alreadyFits is { Complete: true, RetentionSteps: 0, PendingRetentionSteps: 3 } &&
            chain.ListWorkspaces().Count == 2 && !chain.GetRevision(ids[^1]).HistoryTruncated,
            "a satisfied byte target skips destructive retention and reports the deferred steps");
        var planTrim = chain.ForecastGarbage(trim).PlanBatches(1, 0);
        Check(planTrim.Count >= 3 && planTrim.Take(3).All(b => b is { RetentionSteps: 1, Deletes: 0 }),
            "the forecast includes two binding removals and a history cut before any sweep");
        for (int left = 1; left >= 0; left--)
        {
            var step = chain.CollectGarbage(trim);
            Check(step is { ClosedBindingsRemoved: 1, RetentionSteps: 1, Deleted: 0, Complete: false } &&
                step.PendingRetentionSteps == left + 1 && chain.ListWorkspaces().Count == left &&
                !chain.GetRevision(ids[^1]).HistoryTruncated, "one closed binding consumes exactly one step");
        }
        int truncated = 0;
        finished = false;
        for (int guard = 0; guard < 32 && !finished; guard++)
        {
            var slice = chain.CollectGarbage(new GcOptions { CurrentOnly = true, MaxDeletes = 1, TimeBudget = TimeSpan.FromTicks(1) });
            truncated += slice.TruncatedSnapshots;
            remaining = slice.RemainingBytes;
            finished = slice.Complete;
            if (slice is { Deleted: 0, TruncatedSnapshots: 0, Complete: false })
                throw new InvalidOperationException("a limited truncation batch made no progress");
        }
        Check(finished && truncated == 1 && chain.GetRevision(ids[^1]) is { HistoryTruncated: true, Depth: 0 } &&
            remaining == Stored(db) && chain.CheckIntegrity().Healthy,
            "limited batches truncate history once and stay healthy");

        Throws<ArgumentOutOfRangeException>(() => chain.CollectGarbage(new GcOptions { MaxDeletes = -1 }), "a negative count limit is rejected");
        Throws<ArgumentOutOfRangeException>(() => chain.CollectGarbage(new GcOptions { MaxReclaimedBytes = -1 }), "a negative byte limit is rejected");
        Throws<ArgumentOutOfRangeException>(() => chain.CollectGarbage(new GcOptions { TimeBudget = TimeSpan.FromTicks(-1) }), "a negative time budget is rejected");
        Throws<ArgumentOutOfRangeException>(() => chain.ForecastGarbage(new GcOptions { KeepLast = 0 }), "the forecast validates retention options");
        Throws<ArgumentOutOfRangeException>(() => truncating.PlanBatches(-1, 0), "the plan rejects negative limits");
    }

    // Retired directories reuse the durable reclaim queue and fall back when admission refuses.
    private static async Task Deferred(string root)
    {
        var queued = Fixture(root, "queue", 2);
        var dry = queued.Store.CollectGarbage(new GcOptions { DeferredRetire = true, DryRun = true });
        Check(dry is { DeferredRetires: 2, Deleted: 2 } &&
            queued.Retired.All(id => Directory.Exists(Path.Combine(queued.Db, "generations", id.Value))),
            "a deferred dry run predicts the offered directories without moving them");
        var report = queued.Store.CollectGarbage(new GcOptions { DeferredRetire = true });
        bool identity = OperatingSystem.IsWindows();
        Check(report is { Deleted: 2, Complete: true } && report.DeferredRetires == (identity ? 2 : 0) &&
            queued.Retired.All(id => !Directory.Exists(Path.Combine(queued.Db, "generations", id.Value))) &&
            Stored(queued.Db) == queued.Forecast.RemainingBytes && report.RemainingBytes == Stored(queued.Db),
            "deferred retirement frees the generation path through the reclaim queue");
        var errors = await queued.Store.DrainReclaimsAsync();
        Check(errors.Count == 0 && queued.Store.InspectRecovery().NeedsAttention == false &&
            queued.Store.CheckIntegrity().Healthy, "queued generation retirement drains without errors");

        var disabled = Fixture(root, "disabled", 1, new StoreOptions { MaxPendingReclaims = 0 });
        var inline = disabled.Store.CollectGarbage(new GcOptions { DeferredRetire = true });
        Check(inline is { Deleted: 1, DeferredRetires: 0, Complete: true } &&
            !Directory.Exists(Path.Combine(disabled.Db, "generations", disabled.Retired[0].Value)) &&
            Stored(disabled.Db) == disabled.Forecast.RemainingBytes,
            "a disabled reclaim queue falls back to a synchronous delete");
        var tiny = Fixture(root, "tiny", 1, new StoreOptions { MaxPendingReclaimBytes = 1 });
        var refused = tiny.Store.CollectGarbage(new GcOptions { DeferredRetire = true });
        Check(refused is { Deleted: 1, DeferredRetires: 0, Complete: true } &&
            !Directory.Exists(Path.Combine(tiny.Db, "generations", tiny.Retired[0].Value)) &&
            Stored(tiny.Db) == tiny.Forecast.RemainingBytes,
            "a byte-limited reclaim queue falls back to a synchronous delete");
        var deferredCount = Fixture(root, "deferred-count", 3, new StoreOptions { MaxPendingReclaims = 2 });
        var capped = deferredCount.Store.CollectGarbage(new GcOptions { DeferredRetire = true, MaxDeletes = 1 });
        Check(capped is { Deleted: 1, Complete: false, PendingDeletes: 2 } &&
            deferredCount.Retired.Any(id => !Directory.Exists(Path.Combine(deferredCount.Db, "generations", id.Value))),
            "a count-limited batch retires one directory and leaves the rest");
    }

    private static Case Fixture(string root, string name, int retired, StoreOptions? options = null)
    {
        Directory.CreateDirectory(root);
        string db = Path.Combine(root, name);
        var store = SnapshotStore.Open(db, options);
        var seed = store.Initialize("main", NewSource(root, name + "-source", 2));
        var ids = new List<GenerationId>();
        for (int i = 0; i < retired; i++)
        {
            var ws = store.Fork(seed, Path.Combine(root, name + "-ws" + i));
            File.WriteAllText(Path.Combine(ws.Root, "f0"), name + "-retired-" + i + new string('r', 40 + i * 7));
            ids.Add(ws.Checkpoint().Id);
            ws.Destroy();
        }
        // Distinct directory timestamps make the sweep order of equal-sized retirements deterministic.
        var start = new DateTime(2022, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < ids.Count; i++)
            Directory.SetLastWriteTimeUtc(Path.Combine(db, "generations", ids[i].Value), start.AddMinutes(i));
        return new(store, db, store.ForecastGarbage(), ids);
    }

    private static string NewSource(string root, string name, int files)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        for (int i = 0; i < files; i++)
        {
            string path = Path.Combine(source, "f" + i);
            File.WriteAllText(path, new string((char)('a' + i), 40 + i * 17));
            File.SetLastWriteTimeUtc(path, new DateTime(2021, 1, 1, 0, 0, i, DateTimeKind.Utc));
        }
        return source;
    }

    private static long Stored(string db) =>
        Directory.EnumerateFiles(Path.Combine(db, "generations"), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS budget " + label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS budget " + label); return; }
        throw new Exception(label);
    }
}
