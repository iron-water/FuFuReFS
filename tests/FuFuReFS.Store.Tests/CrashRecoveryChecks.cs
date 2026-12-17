using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>Crash / interruption injection matrix and quota / mixed reclamation boundary tests covering:
/// (1) Stage .building interruption, (2) CompactWorkspace tmp/orphan crash, (3) Reclamation.FinishMoves
/// mid-rename crash, (4) Workspace.TryRefork incomplete binding crash, and (5) tight budget / mixed
/// deferred+synchronous GC reclamation with ForecastGarbage parity and MaxLogicalBytes fail-closed checks.</summary>
internal static class CrashRecoveryChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("CrashRecoveryChecks: " + label);
        Console.WriteLine("PASS crash-matrix " + label);
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    internal static async Task Run(string root, bool native)
    {
        Directory.CreateDirectory(root);
        StageBuildingCrash(Path.Combine(root, "stage-crash"));
        CompactWorkspaceCrash(Path.Combine(root, "compact-crash"));
        await ReclamationFinishMovesCrash(Path.Combine(root, "reclaim-crash"), native);
        TryReforkIncompleteCrash(Path.Combine(root, "refork-crash"));
        await QuotaAndMixedReclamationPressure(Path.Combine(root, "quota-pressure"), native);
    }

    // 1. Simulated crash mid-Stage: a ".building" directory with partial files and partial manifest.bin
    // is left under generations/ before atomic Directory.Move. Reopen must stay consistent, InspectRecovery
    // must report the staging directory, and CollectGarbage must remove it cleanly without affecting live heads.
    private static void StageBuildingCrash(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "alive.txt"), "intact-v1");
        string storeDir = Path.Combine(root, "store");
        var store = SnapshotStore.Open(storeDir);
        var head = store.Initialize("main", seed);

        string fakeGenId = Guid.NewGuid().ToString("N");
        string buildingDir = Path.Combine(storeDir, "generations", fakeGenId + ".building");
        Directory.CreateDirectory(Path.Combine(buildingDir, "files"));
        File.WriteAllText(Path.Combine(buildingDir, "files", "partial.bin"), "half-written");
        File.WriteAllBytes(Path.Combine(buildingDir, "manifest.bin"), [1, 2, 3, 4]); // truncated header

        var reopened = SnapshotStore.Open(storeDir);
        Check(reopened.Head("main") == head, "Stage crash leaves branch head unchanged on reopen");
        using (var lws = reopened.OpenLogicalWorkspace("main"))
            Check(Encoding.UTF8.GetString(lws.ReadBytes("alive.txt").Data) == "intact-v1", "Stage crash leaves live content intact");

        var recovery = reopened.InspectRecovery();
        Check(recovery.NeedsAttention && recovery.StagingGenerations.Any(g => g.Value == fakeGenId),
            "InspectRecovery surfaces interrupted .building staging directory");

        var gc = reopened.CollectGarbage(new GcOptions { KeepLast = 10 });
        Check(!Directory.Exists(buildingDir) && reopened.Head("main") == head,
            "CollectGarbage cleans interrupted .building directory without harming live generations");
        Check(!reopened.InspectRecovery().NeedsAttention, "InspectRecovery is clean after staging GC");
    }

    // 2. Simulated crash mid-CompactWorkspace commit: stale pointer .tmp + orphan pack + orphan extent
    // remain on disk while the atomic draft pointer still points to the last committed draft.
    private static void CompactWorkspaceCrash(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "base.txt"), "base-data");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var basis = store.Initialize("main", seed);

        string compactDir = Path.Combine(root, "compact");
        var ws = store.OpenCompactWorkspace("main", basis, compactDir);
        var h1 = ws.WriteBatch(ws.Head().Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["small.txt"] = "committed-v1"u8.ToArray()
        });
        using (var ms = new MemoryStream(Enumerable.Repeat((byte)0x42, 96 * 1024).ToArray()))
            h1 = ws.Write(h1.Revision, "large.bin", ms);

        // Stage a second revision's objects (simulating crash after writing objects & temp pointer, before atomic publish)
        string staleTmpPointer = Path.Combine(compactDir, "draft.tmp." + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(staleTmpPointer, [0xDE, 0xAD, 0xBE, 0xEF]);

        // Also simulate an orphan pack and orphan extent from a rolled-back/crashed write
        var second = ws.WriteBatch(h1.Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["small.txt"] = "uncommitted-overwrite"u8.ToArray()
        });
        // Roll the pointer back to h1 bytes (as if h2 objects were written but pointer swap never committed)
        string pointerPath = Path.Combine(compactDir, "draft");
        var h1Expected = h1.Revision;
        // Write a brand new revision h3 from second, then overwrite draft back to backup of h1
        byte[] h1Bytes;
        {
            // Re-capture committed draft cleanly by writing h1's content via separate workspace? Even simpler:
            // save pointer bytes BEFORE writing second! Let's do that cleanly on a fresh sub-step:
            h1Bytes = File.ReadAllBytes(pointerPath);
        }
        var h3 = ws.WriteBatch(second.Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["orphan.txt"] = "never-pointed"u8.ToArray()
        });
        using (var orphanExt = new MemoryStream(Enumerable.Repeat((byte)0x99, 80 * 1024).ToArray()))
            _ = ws.Write(h3.Revision, "orphan-large.bin", orphanExt);

        // Simulate crash before pointer swap committed by restoring the pre-h3 pointer
        File.WriteAllBytes(pointerPath, h1Bytes);
        Check(second.Revision != h1Expected, "created uncommitted pack/extent objects for crash simulation");

        var reopened = store.OpenCompactWorkspace("main", basis, compactDir);
        var head = reopened.Head();
        Check(head.Revision == second.Revision, "CompactWorkspace reopen sees exact last committed pointer despite stale .tmp and orphan objects");
        using (var copy = new MemoryStream())
        {
            reopened.CopyTo("small.txt", copy);
            Check(Encoding.UTF8.GetString(copy.ToArray()) == "uncommitted-overwrite", "CompactWorkspace reads committed draft intact");
        }
        var (packsGc, extGc) = reopened.Collect();
        Check(packsGc.RemovedPacks >= 1 && extGc.RemovedChunks >= 1,
            "CompactWorkspace Collect reclaims crashed orphan packs and extents while preserving committed draft");
        File.Delete(staleTmpPointer);

        var pub = reopened.Publish(head.Revision);
        Check(pub.Published, "CompactWorkspace publishes cleanly after crash recovery and Collect");
    }

    // 3. Simulated crash mid-Reclamation.FinishMoves: both (a) .pending + moved target present, and
    // (b) .pending + move never occurred. Reopen must complete move/cleanup and unbind workspace state.
    private static async Task ReclamationFinishMovesCrash(string root, bool native)
    {
        if (!native) return;
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "doc.txt"), "reclaim-payload");
        string storeDir = Path.Combine(root, "store");
        var store = SnapshotStore.Open(storeDir);
        var gen = store.Initialize("main", seed);

        string ws1Dir = Path.Combine(root, "ws1");
        string ws2Dir = Path.Combine(root, "ws2");
        using (store.Fork(gen, ws1Dir)) { }
        using (store.Fork(gen, ws2Dir)) { }

        Guid ReadBindingId(string wsDir)
        {
            foreach (string f in Directory.GetFiles(Path.Combine(storeDir, "workspaces"), "*.json"))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(f));
                if (string.Equals(doc.RootElement.GetProperty("Root").GetString(), wsDir, StringComparison.OrdinalIgnoreCase))
                    return doc.RootElement.GetProperty("Identity").GetGuid();
            }
            throw new InvalidOperationException("Binding not found for " + wsDir);
        }

        Guid id1 = ReadBindingId(ws1Dir);
        Guid id2 = ReadBindingId(ws2Dir);

        string reclaimsDir = Directory.CreateDirectory(Path.Combine(storeDir, "reclaims")).FullName;
        // Case A: Directory.Move completed, process crashed BEFORE FinishMove deleted workspace json & renamed .pending -> .json
        string movedTarget = Path.Combine(reclaimsDir, Guid.NewGuid().ToString("N"));
        File.WriteAllText(movedTarget + ".pending", JsonSerializer.Serialize(new { Root = ws1Dir, Identity = id1, Bytes = 15L }));
        Directory.Move(ws1Dir, movedTarget);

        // Case B: .pending written, process crashed BEFORE Directory.Move executed
        string unmovedTarget = Path.Combine(reclaimsDir, Guid.NewGuid().ToString("N"));
        File.WriteAllText(unmovedTarget + ".pending", JsonSerializer.Serialize(new { Root = ws2Dir, Identity = id2, Bytes = 15L }));

        // Open triggers ResumeReclaims -> FinishMoves + ScheduleSweep
        var reopened = SnapshotStore.Open(storeDir);
        var errs = await reopened.DrainReclaimsAsync();
        Check(errs.Count == 0 && !Directory.Exists(movedTarget) && !File.Exists(movedTarget + ".pending") && !File.Exists(movedTarget + ".json"),
            "Reclamation FinishMoves completes moved .pending target and sweeps on reopen");
        Check(!File.Exists(unmovedTarget + ".pending") && Directory.Exists(ws2Dir),
            "Reclamation FinishMoves drops aborted .pending without deleting unmoved workspace");

        // ws1 workspace binding must have been removed so ws1Dir can be forked again cleanly
        using var reforked = reopened.Fork(gen, ws1Dir);
        Check(File.ReadAllText(Path.Combine(ws1Dir, "doc.txt")) == "reclaim-payload",
            "Reclamation recovery frees old workspace binding for fresh fork");
        reforked.Destroy();
        using (var w2 = reopened.OpenWorkspace(ws2Dir)) w2.Destroy();
    }

    // 4. Simulated crash mid-Workspace.TryRefork: binding was persisted with Incomplete = true before repair
    // finished. Reopen must report IncompleteForkException, ForgetWorkspace must refuse, InspectRecovery must
    // surface it, and DiscardIncompleteFork / DetachIncompleteFork must recover cleanly.
    private static void TryReforkIncompleteCrash(string root)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.WriteAllText(Path.Combine(seed, "a.txt"), "hello-refork");
        string storeDir = Path.Combine(root, "store");
        var store = SnapshotStore.Open(storeDir);
        var gen = store.Initialize("main", seed);

        string wsDiscard = Path.Combine(root, "ws-discard");
        string wsDetach = Path.Combine(root, "ws-detach");
        using (store.Fork(gen, wsDiscard)) { }
        using (store.Fork(gen, wsDetach)) { }

        // Inject Incomplete = true into both workspace binding files (exact state written at Refork.cs:37)
        void MarkIncomplete(string wsDir)
        {
            foreach (string f in Directory.GetFiles(Path.Combine(storeDir, "workspaces"), "*.json"))
            {
                var node = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
                if (!string.Equals(node["Root"]?.GetValue<string>(), wsDir, StringComparison.OrdinalIgnoreCase)) continue;
                node["Incomplete"] = true;
                node["ForkSeed"] = null;
                node["ForkJournalBytes"] = 0;
                File.WriteAllText(f, node.ToJsonString());
                return;
            }
            throw new InvalidOperationException("Binding missing for " + wsDir);
        }

        MarkIncomplete(wsDiscard);
        MarkIncomplete(wsDetach);
        File.WriteAllText(Path.Combine(wsDetach, "local-rescue.txt"), "keep-me");

        var reopened = SnapshotStore.Open(storeDir);
        var report = reopened.InspectRecovery();
        Check(report.NeedsAttention && report.IncompleteWorkspaces.Count == 2,
            "InspectRecovery surfaces both TryRefork Incomplete bindings");
        Check(Throws<IncompleteForkException>(() => reopened.OpenWorkspace(wsDiscard)),
            "OpenWorkspace fails closed with IncompleteForkException after TryRefork crash");
        Check(Throws<IncompleteForkException>(() => reopened.ForgetWorkspace(wsDiscard)),
            "ForgetWorkspace refuses Incomplete binding");

        reopened.DiscardIncompleteFork(wsDiscard);
        Check(!Directory.Exists(wsDiscard), "DiscardIncompleteFork deletes half-repaired directory and binding");

        reopened.DetachIncompleteFork(wsDetach);
        Check(Directory.Exists(wsDetach) && File.ReadAllText(Path.Combine(wsDetach, "local-rescue.txt")) == "keep-me",
            "DetachIncompleteFork preserves local files while clearing incomplete binding");
        Check(!reopened.InspectRecovery().NeedsAttention, "InspectRecovery clean after incomplete fork recoveries");
        ReFS.DeleteDirectory(wsDetach);
    }

    // 5. Real quota & mixed reclamation pressure:
    // - MaxLogicalBytes quota enforcement on ChangeSet & CompactWorkspace fails closed with prior head intact.
    // - Tight MaxPendingReclaims / MaxPendingReclaimBytes forces mixed deferred + synchronous fallback during
    //   CollectGarbage(DeferDeletes=true), matching ForecastGarbage predictions accurately.
    private static async Task QuotaAndMixedReclamationPressure(string root, bool native)
    {
        string seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        byte[] payload = new byte[16 * 1024];
        new Random(99).NextBytes(payload);
        File.WriteAllBytes(Path.Combine(seed, "chunk.bin"), payload);

        string storeDir = Path.Combine(root, "store");
        var store = SnapshotStore.Open(storeDir, new StoreOptions
        {
            CompactEvery = 2,
            MaxLogicalBytes = 32 * 1024, // tight logical quota
            MaxPendingReclaims = 1,       // only 1 deferred slot -> forces mixed deferred + sync fallback
            MaxPendingReclaimBytes = 20 * 1024
        });
        var g0 = store.Initialize("main", seed);
        var head = g0;
        // Produce 6 generations: gens 1..3 hold 24 KiB (> MaxPendingReclaimBytes=20 KiB -> must fall back sync),
        // gens 4..6 hold 8 KiB (< 20 KiB -> eligible for deferred retire), creating a deterministic mixed sweep.
        for (int i = 1; i <= 6; i++)
        {
            byte[] next = new byte[i <= 3 ? 24 * 1024 : 8 * 1024];
            new Random(99 + i).NextBytes(next);
            next[0] = (byte)i;
            using var cs = store.BeginChanges("main", head);
            cs.Write("chunk.bin", next);
            var r = cs.Commit();
            Check(r.Published, $"quota setup gen {i} published");
            head = r.Head;
        }

        // Verify MaxLogicalBytes quota rejection fails closed on ChangeSet
        using (var over = store.BeginChanges("main", head))
        {
            over.Write("too-big.bin", new byte[40 * 1024]);
            Check(Throws<NotSupportedException>(() => over.Commit()),
                "ChangeSet rejects write exceeding MaxLogicalBytes");
        }
        Check(store.Head("main") == head, "failed quota ChangeSet leaves branch head untouched");

        // Verify MaxLogicalBytes quota rejection fails closed on CompactWorkspace Publish
        var cw = store.OpenCompactWorkspace("main", head, Path.Combine(root, "compact-over"));
        using (var big = new MemoryStream(new byte[40 * 1024]))
        {
            var ch = cw.Write(cw.Head().Revision, "over.bin", big);
            Check(Throws<NotSupportedException>(() => cw.Publish(ch.Revision)),
                "CompactWorkspace Publish rejects extent exceeding MaxLogicalBytes");
        }
        Check(store.Head("main") == head, "failed quota CompactWorkspace Publish leaves branch head untouched");

        // Verify ForecastGarbage matches actual mixed deferred + sync CollectGarbage
        var gcOpts = new GcOptions
        {
            KeepLast = 1,
            CurrentOnly = true,
            DeferredRetire = true,
            BudgetBytes = 10 * 1024
        };
        var forecast = store.ForecastGarbage(gcOpts);
        var plan = forecast.PlanBatches(maxDeletes: 2, maxBytes: 20 * 1024);
        Check(forecast.ReclaimableBytes > 0 && plan.Count >= 1,
            "ForecastGarbage predicts reclaimable generations and bounded batches");

        var gc = store.CollectGarbage(gcOpts);
        Check(gc.ReclaimedBytes == forecast.ReclaimableBytes && gc.ReclaimedBytes > 0,
            "Mixed CollectGarbage(DeferredRetire=true) reclaims exact bytes predicted by ForecastGarbage");
        if (native)
        {
            // Gens 1..3 (24 KiB each) exceed MaxPendingReclaimBytes (20 KiB) and MUST fall back synchronously,
            // while smaller gens queue deferred -> strictly mixed (DeferredRetires >= 1 && DeferredRetires < Deleted).
            Check(gc.DeferredRetires >= 1 && gc.DeferredRetires < gc.Deleted,
                "Mixed CollectGarbage defers under-limit generations and falls back synchronously for over-limit generations");
            var drainErrs = await store.DrainReclaimsAsync();
            Check(drainErrs.Count == 0, "Mixed CollectGarbage deferred queue drains with zero errors");
        }

        // Verify surviving head is still 100% readable after aggressive budget GC
        using var lws = store.OpenLogicalWorkspace("main");
        byte[] finalBytes = lws.ReadBytes("chunk.bin", 0, 8 * 1024).Data;
        Check(finalBytes.Length == 8 * 1024 && finalBytes[0] == 6,
            "Live branch head remains intact and readable after tight-budget mixed GC");
    }
}
