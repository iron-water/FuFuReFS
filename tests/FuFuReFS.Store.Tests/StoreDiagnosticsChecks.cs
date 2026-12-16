using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

internal static class StoreDiagnosticsChecks
{
    public static void Run(string root)
    {
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "stores"));
        Directory.CreateDirectory(Path.Combine(root, "workspaces"));
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("diagnostics: " + name);
            Console.WriteLine("PASS diagnostics " + name);
        }
        string P(string name) => Path.Combine(root, name);
        bool Same(string left, string right) => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        string WriteSource(string name, params (string Path, string Text)[] files)
        {
            string directory = Directory.CreateDirectory(P(Path.Combine("sources", name))).FullName;
            foreach (var (relative, text) in files)
            {
                string full = Path.Combine(directory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            return directory;
        }
        (string Path, long Length, long Ticks)[] Listing(string storeRoot) =>
            Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories)
                .Select(file => (Path.GetRelativePath(storeRoot, file), new FileInfo(file).Length, File.GetLastWriteTimeUtc(file).Ticks))
                .OrderBy(entry => entry.Item1, StringComparer.Ordinal).ToArray();
        string Payload(SnapshotStore store, GenerationId id, string relative) =>
            Path.Combine(store.Root, "generations", id.Value, "files", relative);
        (SnapshotStore Store, GenerationId Seed, GenerationId Delta, string Work) CreateHistory(string name)
        {
            string source = WriteSource(name, ("f1", "alpha"), ("f2", "beta"), ("f3", "alpha"));
            var store = SnapshotStore.Open(P(Path.Combine("stores", name)), new StoreOptions { CompactEvery = 16 });
            var seed = store.Initialize("trunk", source);
            string work = P(Path.Combine("workspaces", name));
            var workspace = store.Fork("trunk", work);
            File.WriteAllText(Path.Combine(work, "f1"), "ALPHA");
            var delta = workspace.Checkpoint().Id;
            workspace.Dispose();
            return (store, seed, delta, work);
        }
        bool StatisticsFailClosed(SnapshotStore store)
        {
            try { store.MeasurePayloads(); return false; }
            catch (InvalidDataException e) when (e.Message.Contains("manifest", StringComparison.Ordinal)) { return true; }
        }

        // Branch listing, workspace status, retention and payload accounting.
        string sourceA = WriteSource("a", ("a", "hello"), (Path.Combine("dir", "b"), "hello"), ("snap", "snap"));
        var storeA = SnapshotStore.Open(P(Path.Combine("stores", "a")), new StoreOptions
        {
            CompactEvery = 2,
            Policy = name => name == "snap" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track
        });
        var seedA = storeA.Initialize("main", sourceA);
        storeA.CreateBranch("other", seedA);
        storeA.Pin(seedA);
        var branchesA = storeA.ListBranches();
        Check(branchesA.Count == 2 && branchesA[0].Name == "main" && branchesA[1].Name == "other" &&
            branchesA.All(b => b.Head == seedA && b.Pinned && b.Error == null && b.HeadAvailable &&
                b.Revision is { Depth: 0, StorageParent: null, HistoryTruncated: false, DataReclaimed: false } &&
                b.Revision.LogicalParents.Count == 0),
            "list branches reports names, heads, pins and revisions");
        Check(storeA.DeleteBranch("other", seedA) && storeA.ListBranches().Single().Name == "main",
            "deleting a branch updates the listing");

        string workA = P(Path.Combine("workspaces", "a"));
        GenerationId firstId, secondId;
        using (var workspace = storeA.Fork("main", workA))
        {
            var status = storeA.GetWorkspaceStatus(workA);
            Check(storeA.ListWorkspaces().Count == 1 && status != null && Same(status.Root!, workA) && status.Owned &&
                status.Base == seedA && status.Current == seedA && !status.Incomplete && status.RootPresent &&
                !status.RootIsLink && status.Error == null && status.Lease == WorkspaceLeaseState.Active &&
                status.BaseRevision is { Depth: 0, StorageParent: null, HistoryTruncated: false, DataReclaimed: false } &&
                status.CurrentRevision is { Depth: 0, DataReclaimed: false } && status.BaseAvailable && status.CurrentAvailable,
                "workspace status reports an open lease and readable generations");
            if (OperatingSystem.IsWindows())
                Check(status!.IdentityMatches == true, "workspace identity is verified through native file ids");
            else
                Check(status!.IdentityMatches == null, "workspace identity needs native file ids");
            Check(storeA.GetWorkspaceStatus(P(Path.Combine("workspaces", "absent"))) == null,
                "unregistered directory has no workspace status");

            File.WriteAllText(Path.Combine(workspace.Root, "a"), "changed");
            firstId = workspace.Checkpoint().Id;
            var firstInfo = storeA.GetRevision(firstId);
            Check(firstInfo.Depth == 1 && firstInfo.StorageParent == seedA && firstInfo.LogicalParents.SequenceEqual([seedA]),
                "first checkpoint keeps a storage delta");
            File.WriteAllText(Path.Combine(workspace.Root, "dir", "b"), "second");
            secondId = workspace.Checkpoint().Id;
            var secondInfo = storeA.GetRevision(secondId);
            Check(secondInfo.Depth == 0 && secondInfo.StorageParent == null && secondInfo.LogicalParents.SequenceEqual([firstId]),
                "second checkpoint compacts with logical history");
            var live = storeA.ListWorkspaces().Single();
            Check(live.Base == seedA && live.Current == secondId && live.Lease == WorkspaceLeaseState.Active &&
                live.CurrentRevision is { Depth: 0, DataReclaimed: false },
                "binding tracks the latest checkpoint while open");
        }
        var closedA = storeA.ListWorkspaces().Single();
        Check(closedA.Lease == WorkspaceLeaseState.Idle && closedA.Current == secondId && closedA.Error == null,
            "disposing a workspace leaves an idle marker without deleting it");

        var retentionA = storeA.InspectRetention();
        var seedRetention = retentionA.Generations.Single(g => g.Id == seedA);
        var deltaRetention = retentionA.Generations.Single(g => g.Id == firstId);
        var tipRetention = retentionA.Generations.Single(g => g.Id == secondId);
        Check(retentionA.Branches.Count == 1 && retentionA.Pins.SequenceEqual([seedA]) && retentionA.Workspaces.Count == 1 &&
            retentionA.Generations.Count == 3 && retentionA.Expired == 0 && retentionA.Truncated == 0 &&
            retentionA.Unreachable == 0 && retentionA.Issues.Count == 0,
            "retention summarises roots and generations");
        Check(seedRetention is { Pinned: true, Reachable: true, DataReclaimed: false, Error: null } &&
            seedRetention.Roots.Contains(new GenerationRoot(GenerationRootKind.Head, "main")) &&
            seedRetention.Roots.Contains(new GenerationRoot(GenerationRootKind.Pin, seedA.Value)) &&
            seedRetention.Roots.Contains(new GenerationRoot(GenerationRootKind.WorkspaceBase, closedA.Root!)) &&
            deltaRetention is { Pinned: false, Reachable: true, DataReclaimed: false } && deltaRetention.Roots.Count == 0 &&
            tipRetention is { Pinned: false, Reachable: true, DataReclaimed: false } &&
            tipRetention.Roots.Contains(new GenerationRoot(GenerationRootKind.WorkspaceCurrent, closedA.Root!)) &&
            tipRetention.Roots.Count == 1,
            "retention names the roots and pins of each generation");

        var integrityA = storeA.CheckIntegrity();
        var seedIntegrity = integrityA.Generations.Single(g => g.Id == seedA);
        var deltaIntegrity = integrityA.Generations.Single(g => g.Id == firstId);
        var tipIntegrity = integrityA.Generations.Single(g => g.Id == secondId);
        Check(integrityA.Healthy && integrityA.Issues.Count == 0 && integrityA.Generations.Count == 3 &&
            integrityA.Generations.All(g => g.Reachable && g.ManifestVerified && !g.DataReclaimed && g.Issues.Count == 0) &&
            seedIntegrity is { Entries: 4, Files: 3, Directories: 1, Links: 0, SnapshotOnlyFiles: 1, LogicalBytes: 14,
                PayloadSourcesChecked: 3, PayloadSourcesVerified: 3, PayloadBytesVerified: 14 } &&
            deltaIntegrity is { Entries: 4, Files: 3, LogicalBytes: 16,
                PayloadSourcesChecked: 3, PayloadSourcesVerified: 3, PayloadBytesVerified: 16 } &&
            tipIntegrity is { Entries: 4, Files: 3, LogicalBytes: 17,
                PayloadSourcesChecked: 3, PayloadSourcesVerified: 3, PayloadBytesVerified: 17 } &&
            integrityA.SourcesHashed == 5 && integrityA.BytesHashed == 27,
            "integrity verifies manifests, chains and stored payload hashes");

        var payloadsA = storeA.MeasurePayloads();
        Check(payloadsA is { Generations: 3, Files: 9, Directories: 3, Links: 0, SnapshotOnlyFiles: 3, LogicalBytes: 47,
                UniquePayloads: 4, UniquePayloadBytes: 22, StoredSources: 5, StoredSourceBytes: 27, ReclaimedExcluded: 0 } &&
            payloadsA.DuplicateLogicalBytes == 25,
            "payload statistics deduplicate content by digest");
        var singleA = storeA.MeasurePayloads(seedA);
        Check(singleA is { Generations: 1, Files: 3, SnapshotOnlyFiles: 1, LogicalBytes: 14, UniquePayloads: 2,
                UniquePayloadBytes: 9, StoredSources: 3, StoredSourceBytes: 14 } && singleA.DuplicateLogicalBytes == 5,
            "single generation statistics describe its visible tree");

        var gcA = storeA.CollectGarbage(new GcOptions { KeepLast = 1 });
        var retentionAfter = storeA.InspectRetention();
        Check(gcA.ExpiredSnapshots == 1 && retentionAfter.Expired == 1 &&
            retentionAfter.Generations.Single(g => g.Id == firstId) is { DataReclaimed: true, Reachable: true } &&
            !retentionAfter.Generations.Single(g => g.Id == seedA).DataReclaimed &&
            !retentionAfter.Generations.Single(g => g.Id == secondId).DataReclaimed,
            "gc expires one generation and retention reports the marker");
        var payloadsAfter = storeA.MeasurePayloads();
        Check(payloadsAfter is { Generations: 2, ReclaimedExcluded: 1, Files: 6, Directories: 2, SnapshotOnlyFiles: 2,
                LogicalBytes: 31, UniquePayloads: 4, UniquePayloadBytes: 22, StoredSources: 5, StoredSourceBytes: 27 } &&
            payloadsAfter.DuplicateLogicalBytes == 9,
            "payload statistics exclude reclaimed generations");
        try { storeA.MeasurePayloads(firstId); throw new InvalidOperationException("diagnostics: measured expired payloads"); }
        catch (InvalidOperationException e) when (e.Message.Contains("reclaimed", StringComparison.OrdinalIgnoreCase))
        { Check(true, "measuring an expired generation fails closed"); }
        var integrityAfter = storeA.CheckIntegrity();
        Check(integrityAfter.Healthy && integrityAfter.Issues.Count == 0 &&
            integrityAfter.Generations.Single(g => g.Id == firstId) is { DataReclaimed: true, ManifestVerified: true,
                PayloadSourcesChecked: 0, PayloadSourcesVerified: 0, Files: 3, LogicalBytes: 16, Healthy: true } &&
            integrityAfter.Generations.Single(g => g.Id == secondId) is { DataReclaimed: false, PayloadSourcesVerified: 3 },
            "expired generations keep verified metadata and skip payload checks");

        // Unreachable manifests, option filters and hash-free verification.
        string sourceB = WriteSource("b", ("f1", "alpha"), ("f2", "beta"), ("f3", "alpha"));
        var storeB = SnapshotStore.Open(P(Path.Combine("stores", "b")), new StoreOptions { CompactEvery = 2 });
        var seedB = storeB.Initialize("trunk", sourceB);
        GenerationId deltaB, tipB, orphanId;
        using (var workspace = storeB.Fork("trunk", P(Path.Combine("workspaces", "b"))))
        {
            File.WriteAllText(Path.Combine(workspace.Root, "f1"), "ALPHA");
            deltaB = workspace.Checkpoint().Id;
            File.WriteAllText(Path.Combine(workspace.Root, "f2"), "BETA");
            tipB = workspace.Checkpoint().Id;
        }
        using (var orphan = storeB.Fork(seedB, P(Path.Combine("workspaces", "b-orphan"))))
        {
            File.WriteAllText(Path.Combine(orphan.Root, "f3"), "GAMMA");
            orphanId = orphan.Checkpoint().Id;
            orphan.Destroy();
        }
        var fullB = storeB.CheckIntegrity();
        Check(fullB.Healthy && fullB.Generations.Count == 4 &&
            fullB.Generations.Single(g => g.Id == orphanId) is { Reachable: false, ManifestVerified: true, Healthy: true } &&
            fullB.Generations.Where(g => g.Id != orphanId).All(g => g.Reachable) &&
            fullB.Generations.All(g => g.PayloadSourcesVerified == 3 && g.PayloadBytesVerified == 14),
            "integrity inspects unpublished manifests without failing them");
        var reachableB = storeB.CheckIntegrity(new IntegrityOptions { IncludeUnreachable = false, HashPayloads = false });
        Check(reachableB.Healthy && reachableB.Generations.Count == 3 &&
            reachableB.Generations.All(g => g.Reachable && g.PayloadSourcesChecked == 3 && g.PayloadSourcesVerified == 3 &&
                g.PayloadBytesVerified == 14) && reachableB.SourcesHashed == 0 && reachableB.BytesHashed == 0,
            "integrity options filter unreachable manifests and skip hashing");
        var retentionB = storeB.InspectRetention();
        Check(retentionB.Unreachable == 1 && retentionB.Expired == 0 && retentionB.Truncated == 0 &&
            retentionB.Generations.Single(g => g.Id == orphanId) is { Reachable: false, Pinned: false, DataReclaimed: false,
                Error: null } && retentionB.Branches.Single().Head == seedB && retentionB.Branches.Single().HeadAvailable,
            "retention counts unreferenced manifests");

        // Diagnostics are read-only and keep a healthy store free of recovery findings.
        string sourceR = WriteSource("r", ("r1", "one"), ("r2", "one"));
        var storeR = SnapshotStore.Open(P(Path.Combine("stores", "readonly")));
        var seedR = storeR.Initialize("main", sourceR);
        string workR = P(Path.Combine("workspaces", "readonly"));
        using (var workspace = storeR.Fork("main", workR))
        {
            File.WriteAllText(Path.Combine(workspace.Root, "r1"), "two");
            workspace.Checkpoint();
        }
        var before = Listing(storeR.Root);
        var quietRetention = storeR.InspectRetention();
        var quietRecovery = storeR.InspectRecovery();
        var quietIntegrity = storeR.CheckIntegrity();
        Check(storeR.ListBranches().Single().Name == "main" && storeR.ListWorkspaces().Count == 1 &&
            storeR.GetWorkspaceStatus(workR) is { Lease: WorkspaceLeaseState.Idle, Error: null },
            "read-only store lists branches and idle workspace bindings");
        Check(storeR.GetWorkspaceStatus(P(Path.Combine("workspaces", "absent"))) == null,
            "unregistered directory lookup stays null");
        _ = storeR.MeasurePayloads();
        _ = storeR.MeasurePayloads(seedR);
        _ = storeR.CheckIntegrity(new IntegrityOptions { HashPayloads = false, IncludeUnreachable = false });
        var after = Listing(storeR.Root);
        Check(before.SequenceEqual(after) && !Directory.Exists(Path.Combine(storeR.Root, "reclaims")),
            "diagnostics leave every store file unchanged");
        Check(quietIntegrity.Healthy && quietIntegrity.Issues.Count == 0 && quietRetention.Issues.Count == 0 &&
            quietRetention.Generations.Count == 2 && quietRetention.Expired == 0 && quietRetention.Unreachable == 0 &&
            !quietRecovery.NeedsAttention && quietRecovery.Reclaims.Count == 0 && quietRecovery.StagingGenerations.Count == 0 &&
            quietRecovery.IncompleteWorkspaces.Count == 0 && quietRecovery.StaleWorkspaces.Count == 0 &&
            quietRecovery.UnavailableRoots.Count == 0 && quietRecovery.Issues.Count == 0,
            "healthy store reports no integrity or recovery findings");

        // Tampered payloads, manifests, chains and reclaimed live roots.
        var hashCase = CreateHistory("corrupt-hash");
        string tampered = Payload(hashCase.Store, hashCase.Seed, "f3");
        File.SetAttributes(tampered, FileAttributes.Normal);
        File.WriteAllText(tampered, "OMEGA");
        var hashReport = hashCase.Store.CheckIntegrity();
        var brokenSeed = hashReport.Generations.Single(g => g.Id == hashCase.Seed);
        Check(!hashReport.Healthy && hashReport.Issues.Count == 0 && !brokenSeed.Healthy && brokenSeed.ManifestVerified &&
            brokenSeed is { PayloadSourcesChecked: 3, PayloadSourcesVerified: 2, PayloadBytesVerified: 9 } &&
            brokenSeed.Issues.Any(i => i.Code == "payload-hash" && i.Subject == "f3"),
            "integrity reports a payload hash mismatch");

        var missingCase = CreateHistory("missing-payload");
        string removed = Payload(missingCase.Store, missingCase.Seed, "f2");
        File.SetAttributes(removed, FileAttributes.Normal);
        File.Delete(removed);
        var missingReport = missingCase.Store.CheckIntegrity();
        var missingSeed = missingReport.Generations.Single(g => g.Id == missingCase.Seed);
        Check(!missingReport.Healthy && !missingSeed.Healthy && missingSeed.ManifestVerified &&
            missingSeed is { PayloadSourcesChecked: 3, PayloadSourcesVerified: 2 } &&
            missingSeed.Issues.Any(i => i.Code == "payload-missing" && i.Subject == "f2"),
            "integrity reports a missing payload");

        var manifestCase = CreateHistory("corrupt-manifest");
        string manifest = Path.Combine(manifestCase.Store.Root, "generations", manifestCase.Delta.Value, "manifest.bin");
        File.SetAttributes(manifest, FileAttributes.Normal);
        var damaged = File.ReadAllBytes(manifest);
        damaged[^1] ^= 0x5A;
        File.WriteAllBytes(manifest, damaged);
        var manifestReport = manifestCase.Store.CheckIntegrity();
        var corrupt = manifestReport.Generations.Single(g => g.Id == manifestCase.Delta);
        Check(!manifestReport.Healthy && corrupt is { ManifestVerified: false, Healthy: false, Revision: null, Entries: 0 } &&
            corrupt.Issues.Any(i => i.Code == "manifest") &&
            manifestReport.Issues.Any(i => i.Code == "generation" && i.Subject == manifestCase.Delta.Value),
            "integrity reports a damaged manifest checksum");
        Check(StatisticsFailClosed(manifestCase.Store), "payload statistics fail closed on a damaged manifest");

        var writableCase = CreateHistory("writable-payload");
        string writable = Payload(writableCase.Store, writableCase.Seed, "f1");
        File.SetAttributes(writable, FileAttributes.Normal);
        var writableReport = writableCase.Store.CheckIntegrity();
        var writableSeed = writableReport.Generations.Single(g => g.Id == writableCase.Seed);
        Check(!writableReport.Healthy && writableSeed is { ManifestVerified: true, PayloadSourcesChecked: 3,
                PayloadSourcesVerified: 2 } && writableSeed.Issues.Count == 1 &&
            writableSeed.Issues.Any(i => i.Code == "payload-writable" && i.Subject == "f1"),
            "integrity reports a writable payload even when length and digest match");
        Check(writableCase.Store.CheckIntegrity(new IntegrityOptions { HashPayloads = false })
                .Generations.Single(g => g.Id == writableCase.Seed).Issues
                .Any(i => i.Code == "payload-writable"),
            "writable payloads are reported without hashing");
        File.WriteAllText(writable, "ALPHA");
        var rewrittenReport = writableCase.Store.CheckIntegrity();
        var rewrittenSeed = rewrittenReport.Generations.Single(g => g.Id == writableCase.Seed);
        Check(rewrittenSeed is { PayloadSourcesVerified: 2 } &&
            rewrittenSeed.Issues.Any(i => i.Code == "payload-writable" && i.Subject == "f1") &&
            rewrittenSeed.Issues.Any(i => i.Code == "payload-hash" && i.Subject == "f1"),
            "writable payloads are still hashed for comparison");

        var chainCase = CreateHistory("broken-chain");
        string parentManifest = Path.Combine(chainCase.Store.Root, "generations", chainCase.Seed.Value, "manifest.bin");
        File.SetAttributes(parentManifest, FileAttributes.Normal);
        File.Delete(parentManifest);
        var chainReport = chainCase.Store.CheckIntegrity();
        var chainDelta = chainReport.Generations.Single(g => g.Id == chainCase.Delta);
        Check(!chainReport.Healthy && chainDelta.ManifestVerified && !chainDelta.Healthy &&
            chainDelta.Issues.Any(i => i.Code == "chain") &&
            chainReport.Issues.Any(i => i.Code == "generation" && i.Subject == chainCase.Seed.Value),
            "integrity reports a broken storage chain");
        Check(StatisticsFailClosed(chainCase.Store), "payload statistics fail closed on a missing manifest");

        var reclaimedCase = CreateHistory("reclaimed-root");
        File.WriteAllBytes(Path.Combine(reclaimedCase.Store.Root, "generations", reclaimedCase.Seed.Value, "data.reclaimed"),
            "1"u8.ToArray());
        var reclaimedRetention = reclaimedCase.Store.InspectRetention();
        var reclaimedSeed = reclaimedRetention.Generations.Single(g => g.Id == reclaimedCase.Seed);
        var reclaimedDelta = reclaimedRetention.Generations.Single(g => g.Id == reclaimedCase.Delta);
        Check(reclaimedRetention.Expired == 1 && reclaimedSeed is { DataReclaimed: true, Reachable: true, Pinned: false } &&
            reclaimedSeed.Roots.Contains(new GenerationRoot(GenerationRootKind.Head, "trunk")) &&
            reclaimedSeed.Roots.Contains(new GenerationRoot(GenerationRootKind.WorkspaceBase, reclaimedCase.Work)) &&
            reclaimedSeed.Roots.Count == 2 && !reclaimedDelta.DataReclaimed &&
            reclaimedDelta.Roots.Contains(new GenerationRoot(GenerationRootKind.WorkspaceCurrent, reclaimedCase.Work)),
            "retention exposes an expired marker on a live root");
        var reclaimedRecovery = reclaimedCase.Store.InspectRecovery();
        Check(reclaimedRecovery.Issues.Any(i => i.Code == "reclaimed-root" && i.Subject == reclaimedCase.Seed.Value) &&
            reclaimedRecovery.UnavailableRoots.Count == 2 &&
            reclaimedRecovery.UnavailableRoots.Contains(new GenerationRoot(GenerationRootKind.Head, "trunk")) &&
            reclaimedRecovery.UnavailableRoots.Contains(new GenerationRoot(GenerationRootKind.WorkspaceBase, reclaimedCase.Work)),
            "recovery lists roots whose data was reclaimed");
        var reclaimedIntegrity = reclaimedCase.Store.CheckIntegrity();
        Check(!reclaimedIntegrity.Healthy && reclaimedIntegrity.Issues.Any(i => i.Code == "reclaimed-root") &&
            reclaimedIntegrity.Generations.Single(g => g.Id == reclaimedCase.Seed) is { ManifestVerified: true, DataReclaimed: true,
                PayloadSourcesChecked: 0, PayloadSourcesVerified: 0, Files: 3, LogicalBytes: 14 } &&
            reclaimedIntegrity.Generations.Single(g => g.Id == reclaimedCase.Delta) is { DataReclaimed: false,
                PayloadSourcesVerified: 3 },
            "integrity skips payloads of a reclaimed root and reports it");

        // Explicit history truncation.
        string sourceT = WriteSource("t", ("tile", "v0"));
        var storeT = SnapshotStore.Open(P(Path.Combine("stores", "truncate")));
        var seedT = storeT.Initialize("main", sourceT);
        GenerationId cutId;
        using (var workspace = storeT.Fork("main", P(Path.Combine("workspaces", "truncate"))))
        {
            File.WriteAllText(Path.Combine(workspace.Root, "tile"), "v1");
            cutId = workspace.Checkpoint().Id;
            Check(storeT.Publish(workspace, "main", seedT).Published, "publish the candidate before truncation");
        }
        var cut = storeT.CollectGarbage(new GcOptions { CurrentOnly = true });
        var truncated = storeT.InspectRetention();
        var cutEntry = truncated.Generations.Single();
        Check(cut.TruncatedSnapshots == 1 && truncated.Truncated == 1 && cutEntry.Id == cutId &&
            cutEntry.Revision is { HistoryTruncated: true, Depth: 0, StorageParent: null, LogicalParents.Count: 0 } &&
            truncated.Expired == 0 && truncated.Unreachable == 0,
            "retention reports explicit history truncation");
        var truncatedIntegrity = storeT.CheckIntegrity();
        Check(truncatedIntegrity.Healthy &&
            truncatedIntegrity.Generations.Single() is { Files: 1, LogicalBytes: 2, Reachable: true, ManifestVerified: true },
            "integrity accepts a truncated full manifest");

        // Recovery diagnostics: unfinished forks, stale bindings, staging and queued reclaims.
        string sourceC = WriteSource("c", ("hot", "early"), (Path.Combine("sub", "f00"), "zero"),
            (Path.Combine("sub", "f01"), "one"));
        string storeCRoot = P(Path.Combine("stores", "recovery"));
        var storeC = SnapshotStore.Open(storeCRoot);
        var seedC = storeC.Initialize("main", sourceC);
        int failures = 0;
        var broken = SnapshotStore.Open(storeCRoot, new StoreOptions
        {
            Policy = name => name == Path.Combine("sub", "f00") && Interlocked.Increment(ref failures) == 2
                ? throw new IOException("injected copy failure") : EntryPolicy.Track
        });
        string incompleteWork = P(Path.Combine("workspaces", "recovery-incomplete"));
        using (var failed = broken.ForkDeferred(seedC, incompleteWork))
        {
            try
            {
                failed.WaitForReadyAsync().GetAwaiter().GetResult();
                throw new InvalidOperationException("diagnostics: incomplete fork was materialized");
            }
            catch (IOException) { Check(failed.Current == seedC, "failed deferred fill keeps the base generation"); }
        }
        var pendingIncomplete = storeC.InspectRecovery();
        var incompleteStatus = pendingIncomplete.IncompleteWorkspaces.Single();
        Check(pendingIncomplete.NeedsAttention && Same(incompleteStatus.Root!, incompleteWork) && incompleteStatus.Incomplete &&
            incompleteStatus.RootPresent && incompleteStatus.Owned && !incompleteStatus.RootIsLink &&
            incompleteStatus.Error == null && incompleteStatus.Lease == WorkspaceLeaseState.Idle &&
            incompleteStatus.Current == seedC,
            "recovery reports an incomplete fork without taking its lease");
        Check(storeC.DiscardIncompleteFork(incompleteWork) && storeC.GetWorkspaceStatus(incompleteWork) == null,
            "explicit recovery removes the incomplete binding");
        var afterDiscard = storeC.InspectRecovery();
        Check(afterDiscard.IncompleteWorkspaces.Count == 0 && !afterDiscard.NeedsAttention,
            "discarding the unfinished fork clears recovery findings");

        string staleWork = P(Path.Combine("workspaces", "recovery-stale"));
        using (var stale = storeC.Fork(seedC, staleWork)) { }
        Directory.Delete(staleWork, true);
        var staleStatus = storeC.GetWorkspaceStatus(staleWork);
        Check(staleStatus is { RootPresent: false, RootIsLink: false, IdentityMatches: null,
                Lease: WorkspaceLeaseState.Idle, Incomplete: false, Error: null } &&
            staleStatus.Base == seedC && staleStatus.Current == seedC &&
            staleStatus.BaseRevision is { Depth: 0, DataReclaimed: false } && staleStatus.BaseAvailable,
            "workspace status observes a missing root without creating a lease");
        var staleRecovery = storeC.InspectRecovery();
        Check(staleRecovery.StaleWorkspaces.Any(w => w.Root != null && Same(w.Root, staleWork)) &&
            staleRecovery.IncompleteWorkspaces.Count == 0 && staleRecovery.NeedsAttention,
            "recovery lists a stale binding");
        storeC.ForgetWorkspace(staleWork);

        string stagedId = Guid.NewGuid().ToString("N");
        string stagingDir = Path.Combine(storeC.Root, "generations", stagedId + ".building");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllText(Path.Combine(stagingDir, "partial"), "staged");
        var stagedRecovery = storeC.InspectRecovery();
        Check(stagedRecovery.StagingGenerations.SequenceEqual([new GenerationId(stagedId)]) &&
            File.Exists(Path.Combine(stagingDir, "partial")),
            "recovery reports interrupted staging without deleting it");
        var stagedIntegrity = storeC.CheckIntegrity();
        Check(stagedIntegrity.Healthy && stagedIntegrity.Generations.All(g => g.Id.Value != stagedId) &&
            stagedIntegrity.Issues.Count == 0,
            "integrity ignores staging directories");
        Directory.Delete(stagingDir, true);

        string trash = Path.Combine(storeC.Root, "reclaims");
        Directory.CreateDirectory(trash);
        string queuedName = Guid.NewGuid().ToString("N"), movingName = Guid.NewGuid().ToString("N");
        string queuedTarget = Path.Combine(trash, queuedName);
        Directory.CreateDirectory(queuedTarget);
        File.WriteAllText(Path.Combine(queuedTarget, "data"), "payload");
        string queuedRoot = P("recovery-queued-root");
        File.WriteAllText(Path.Combine(trash, queuedName + ".json"), JsonSerializer.Serialize(new
        {
            Root = queuedRoot, Identity = Guid.NewGuid(), Bytes = 7L, Failure = "busy"
        }));
        string movingRoot = P("recovery-moving-root");
        File.WriteAllText(Path.Combine(trash, movingName + ".pending"), JsonSerializer.Serialize(new
        {
            Root = movingRoot, Identity = Guid.NewGuid(), Bytes = 0L
        }));
        var reclaimRecovery = storeC.InspectRecovery();
        var queued = reclaimRecovery.Reclaims.Single(r => r.Name == queuedName);
        var moving = reclaimRecovery.Reclaims.Single(r => r.Name == movingName);
        Check(reclaimRecovery.Reclaims.Count == 2 && queued.Root == queuedRoot && queued.LogicalBytes == 7 &&
            queued.Failure == "busy" && !queued.MovePending && queued.TargetPresent &&
            moving.Root == movingRoot && moving.LogicalBytes == 0 && moving.Failure == null &&
            moving.MovePending && !moving.TargetPresent && moving.TargetIdentityMatches == null,
            "recovery reports queued, failed and interrupted reclaims");
        if (OperatingSystem.IsWindows())
            Check(queued.TargetIdentityMatches == false && reclaimRecovery.Issues.Any(i => i.Code == "reclaim-identity"),
                "recovery flags a replaced reclaim target");
        else
            Check(queued.TargetIdentityMatches == null && reclaimRecovery.Issues.All(i => i.Code != "reclaim-identity"),
                "reclaim identity requires native file ids");
        Check(File.Exists(Path.Combine(trash, queuedName + ".json")) && Directory.Exists(queuedTarget) &&
            File.Exists(Path.Combine(trash, movingName + ".pending")),
            "recovery inspection leaves reclaim records in place");
        Directory.Delete(queuedTarget, true);
        File.Delete(Path.Combine(trash, queuedName + ".json"));
        File.Delete(Path.Combine(trash, movingName + ".pending"));
        var cleanRecovery = storeC.InspectRecovery();
        Check(!cleanRecovery.NeedsAttention && cleanRecovery.Reclaims.Count == 0 && cleanRecovery.StaleWorkspaces.Count == 0 &&
            cleanRecovery.IncompleteWorkspaces.Count == 0 && cleanRecovery.StagingGenerations.Count == 0 &&
            cleanRecovery.UnavailableRoots.Count == 0 && cleanRecovery.Issues.Count == 0,
            "cleaned store has no recovery findings");
    }
}
