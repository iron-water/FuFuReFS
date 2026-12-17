using FuFuReFS;
using FuFuReFS.Store;

string parent = args switch
{
    [] => Path.GetTempPath(),
    ["--refs", var volume] when ReFS.Probe(volume).SupportsBlockCloning => volume,
    _ => throw new ArgumentException("Usage: FuFuReFS.Store.Tests [--refs <ReFS directory>]")
};
string root = Directory.CreateDirectory(Path.Combine(parent, "ff-history-" + Guid.NewGuid().ToString("N"))).FullName;
try
{
    EngineChecks.Run(Path.Combine(root, "engine"));
    CompactConcurrencyChecks.Run(Path.Combine(root, "compact-concurrency"));
    CompactStructureChecks.Run(Path.Combine(root, "compact-structure"));
    PageIntegrityChecks.Run(Path.Combine(root, "page-integrity"));
    PagedQueryChecks.Run(Path.Combine(root, "paged-queries"));
    MergePolicyChecks.Run(Path.Combine(root, "policy-merge"));
    MergeSessionChecks.Run(Path.Combine(root, "merge-session"));
    UnifiedPatchChecks.Run(Path.Combine(root, "patch"), args.Length > 0);
    CommitMetadataChecks.Run(Path.Combine(root, "metadata"));
    DeltaCompareChecks.Run(Path.Combine(root, "compare"));
    WorkspaceBatchChecks.Run(Path.Combine(root, "batch"));
    await WarmReuseChecks.Run(Path.Combine(root, "warm-reuse"), args.Length > 0);
    BackupReuseChecks.Run(Path.Combine(root, "backup-reuse"));
    await BudgetChecks.Run(Path.Combine(root, "budget"), args.Length > 0);
    SmallPackChecks.Run(Path.Combine(root, "pack"));
    ExtentChecks.Run(Path.Combine(root, "extents"));
    WorkspaceAccessChecks.Run(Path.Combine(root, "access"));
    WorkspaceQueryChecks.Run(Path.Combine(root, "queries"));
    ConcurrentChangeChecks.Run(Path.Combine(root, "concurrent"));
    FileHistoryChecks.Run(Path.Combine(root, "file-history"));
    BlameRenameChecks.Run(Path.Combine(root, "blame-rename"));
    StoreDiagnosticsChecks.Run(Path.Combine(root, "diagnostics"));
    await CrashRecoveryChecks.Run(Path.Combine(root, "crash-recovery"), args.Length > 0);
    ChunkStoreChecks.Run(Path.Combine(root, "chunks"));
    LocalBackupChecks.Run(Path.Combine(root, "local-backup"));
    ChangeSetChecks.Run(Path.Combine(root, "changes"), args.Length > 0);
    LogicalWorkspaceChecks.Run(Path.Combine(root, "logical"), args.Length > 0);
    RangeChecks.Run(Path.Combine(root, "ranges"), args.Length > 0);
    BulkForkChecks.Run(Path.Combine(root, "bulk"), args.Length > 0);
    ParityChecks.Run(Path.Combine(root, "parity"), args.Length > 0);
    ForkMetadataChecks.Run(Path.Combine(root, "fork-metadata"), args.Length > 0);
    await ReclaimChecks.Run(Path.Combine(root, "retire"), args.Length > 0);
    await WarmReturnChecks.Run(Path.Combine(root, "warm-return"), args.Length > 0);
    WorkspaceReuseChecks.Run(Path.Combine(root, "workspace-reuse"), args.Length > 0);
    SmallFileChecks.Run(Path.Combine(root, "shared-files"), args.Length > 0);
    await DeferredChecks.Run(Path.Combine(root, "deferred"), args.Length > 0);
    HistoryChecks.Run(Path.Combine(root, "history"));
    MergeChecks.Run(Path.Combine(root, "streaming"));
    MoveChecks.Run(Path.Combine(root, "moves"), args.Length > 0);
    DirectoryDeltaChecks.Run(Path.Combine(root, "directory-delta"), args.Length > 0);
    await WarmAdvanceChecks.Run(Path.Combine(root, "warm-advance"));
    StoreCases.Run(root);
    TimingChecks.Run(Path.Combine(root, "timings"), args.Length > 0);
    BatchCaptureChecks.Run(root, args.Length > 0);
    CaptureFailureChecks.Run(Path.Combine(root, "capture-failures"), args.Length > 0);
    ReadIndexChecks.Run(Path.Combine(root, "read-index"));
    ForkBaselineChecks.Run(Path.Combine(root, "fork-baseline"), args.Length > 0);
    string Dir(string name) => Path.Combine(root, "integration-" + name);
    var store = SnapshotStore.Open(Dir("store"), new() { CompactEvery = 2, RotateAfter = 2 });
    var source = Directory.CreateDirectory(Dir("source")).FullName;
    File.WriteAllText(Path.Combine(source, "a"), "hello");
    File.WriteAllText(Path.Combine(source, "b"), "world");
    var initial = store.Initialize("master", source);
    using var x = store.Fork("master", Dir("x"));
    using var y = store.Fork("master", Dir("y"));
    File.WriteAllText(Path.Combine(x.Root, "a"), "left");
    var left = x.Checkpoint();
    File.WriteAllText(Path.Combine(y.Root, "b"), "right");
    var right = y.Checkpoint();
    Assert(store.Publish(x, "master", initial).Published, "advance first branch");
    Assert(!store.Publish(y, "master", initial, new()).Published, "stale expectation fails even with merge rules");
    var result = store.Publish(y, "master", left.Id, new());
    Assert(result.Published && result.Plan?.HasConflicts == false, "disjoint three-way merge");
    using var z = store.Fork("master", Dir("z"));
    Assert(File.ReadAllText(Path.Combine(z.Root, "a")) == "left" && File.ReadAllText(Path.Combine(z.Root, "b")) == "right", "merged files");
    File.WriteAllText(Path.Combine(z.Root, "a"), "local");
    File.WriteAllText(Path.Combine(y.Root, "a"), "remote");
    var preview = y.InspectChanges();
    Assert(preview.From == right.Id && preview.Changes.Any(e => e.RelativePath == "a") && y.Current == right.Id,
        "preview does not advance cursor or generation");
    var remote = y.Checkpoint();
    Assert(remote.ChangedPaths == 1 && y.InspectChanges().Changes.Count == 0, "checkpoint consumes previewed change");
    var refresh = z.RefreshFrom(remote.Id);
    Assert(refresh.Conflicts.Contains("a") && File.ReadAllText(Path.Combine(z.Root, "a")) == "local", "refresh preserves local edit");
    var again = z.Checkpoint();
    if (args.Length > 0) Assert(again.Incremental, "ReFS checkpoint uses USN after initial identity binding");
    store.Pin(right.Id);
    store.CollectGarbage(new() { KeepClosedWorkspaces = false });
    Assert(store.Manifest(right.Id).GetEntry("b") != null && store.Manifest(z.Current).FileCount == 2, "GC retains pinned and open roots");
    store.Unpin(right.Id);
    var backup = store.PlanBackup();
    Assert(backup.Files.Count > 0 && backup.Files.Select(f => f.Sha256).Distinct().Count() == backup.Files.Count &&
        backup.Rebuildable.Contains("generations/*/rotation/"), "backup selects each digest once and excludes replicas");
    using (var historic = store.Fork(initial, Dir("historic")))
    {
        Assert(historic.Current == initial && File.ReadAllText(Path.Combine(historic.Root, "a")) == "hello", "fork exact old generation");
        historic.Destroy();
    }
    var limited = SnapshotStore.Open(Dir("quota"), new() { MaxFiles = 2 });
    var limitedBase = limited.Initialize("main", source);
    using (var bounded = limited.Fork("main", Dir("bounded")))
    {
        var overflow = Path.Combine(bounded.Root, "extra");
        File.WriteAllText(overflow, "third");
        try { bounded.Checkpoint(); throw new InvalidOperationException("Expected file limit failure."); }
        catch (NotSupportedException) { Assert(bounded.Current == limitedBase, "failed checkpoint leaves old pointer"); }
        File.Delete(overflow);
        Assert(bounded.Checkpoint().ChangedPaths == 0, "checkpoint retries from last good index");
    }
    using var lines = new MemoryStream();
    store.ExportJsonLines(z.Current, lines);
    Assert(lines.Length > 0, "exported generation");
    var backend = PhysicalCopyWorkspaceBackend.Open(Dir("physical"));
    await using var handle = await backend.ForkAsync(new() { Branch = "master", Source = source, Destination = Dir("handle") });
    var head = handle.Generation;
    File.WriteAllText(Path.Combine(handle.Root, "a"), "backend");
    var saved = await backend.CheckpointAsync(handle);
    Assert(backend.Store.Head("master") == head && saved.Generation != head, "backend checkpoint stays local");
    Assert((await backend.PublishAsync(handle, head)).Published, "backend explicit publish");
    await backend.DestroyAsync(handle);
    Assert(!Directory.Exists(handle.Root), "destroy owned workspace");
    if (args.Length > 0)
    {
        var sample = Directory.CreateDirectory(Dir("rotation-source")).FullName;
        var payload = new byte[checked((int)ReFS.Probe(sample).ClusterBytes + 7)];
        payload[0] = 17;
        payload[^1] = 19;
        File.WriteAllBytes(Path.Combine(sample, "block"), payload);
        var rotation = store.Initialize("rotate", sample);
        for (int n = 0; n < 3; n++)
        {
            using var replica = store.Fork("rotate", Dir("replica-" + n));
            Assert(File.ReadAllBytes(Path.Combine(replica.Root, "block")).SequenceEqual(payload), "block clone and tail remain exact");
            replica.Destroy();
        }
        Assert(Directory.EnumerateFiles(Path.Combine(store.Root, "generations", rotation.Value, "rotation"), "*.replica").Any(),
            "generation rotates eligible blocks at low threshold");
    }
    using (var pool = new WarmPool(store, "master", new() { Capacity = 1 }))
    {
        var warm = await pool.WarmAsync();
        Assert(warm.Ready == 1, "prepare a workspace");
        using var rented = await pool.RentAsync(Dir("rented"));
        Assert(rented.FromWarmPool && File.Exists(Path.Combine(rented.Destination, "a")), "rent prebuilt workspace");
        File.AppendAllText(Path.Combine(rented.Destination, "a"), "warm");
        var warmCheckpoint = rented.Workspace.Checkpoint();
        Assert(warmCheckpoint.ChangedPaths == 1 && (args.Length == 0 || warmCheckpoint is { Incremental: true, HashedFiles: 1 }),
            "renamed warm fork tracks the modified file");
        rented.Workspace.Destroy();
        Assert(!Directory.Exists(rented.Destination), "adopted workspace is owned");
    }
    using (var watch = ConflictWatch.Open(new() { RescanInterval = TimeSpan.FromMilliseconds(1) }))
    {
        watch.Add(x.Root, "one").Add(y.Root, "two");
        var baseline = watch.Poll();
        if (args.Length > 0) Assert(baseline.Fallbacks.Count == 0, "watch subscribes to USN before first scan");
        string first = Path.Combine(x.Root, "b");
        var stamp = File.GetLastWriteTimeUtc(first);
        File.WriteAllText(first, "other");
        File.SetLastWriteTimeUtc(first, stamp);
        var localEdit = await watch.PollAsync(TimeSpan.FromMilliseconds(10));
        Assert(localEdit.Changes.Any(c => c.RelativePath == "b") && !localEdit.Conflicts.Any(), "same-length and timestamp edit detected");
        File.WriteAllText(Path.Combine(y.Root, "b"), "other remote");
        var conflict = await watch.PollAsync(TimeSpan.FromMilliseconds(10));
        Assert(conflict.Conflicts.Any(c => c.RelativePath == "b") && watch.Resolve("b"), "same-path conflict across polls");
        if (args.Length > 0) Assert(conflict.Changes.All(c => !c.Rescanned), "no fallback scan for ReFS watch");
    }
    var sink = new ManifestSink(true);
    var clone = ReFS.CloneDirectory(source, Dir("sink"), new() { ManifestSink = sink, Policy = p => p == "a" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track });
    Assert(clone.SnapshotEntries == 1 && sink.Build(source).GetEntry("a")!.SnapshotOnly && File.Exists(Path.Combine(Dir("sink"), "a")), "snapshot-only manifests include bytes");
    var original = Path.Combine(Dir("sink"), "a");
    File.WriteAllText(original, "HELLO");
    var tracked = sink.Build(source);
    var observed = ReFS.CaptureManifest(Dir("sink"), hashContents: true);
    Assert(tracked.Compare(observed).Count == 0 && tracked.Compare(observed, includeSnapshotOnly: true).Count == 1,
        "ordinary diffs hide snapshot-only edits but full comparisons include them");
    File.SetLastWriteTimeUtc(original, File.GetLastWriteTimeUtc(Path.Combine(source, "a")));
    Assert(ReFS.SyncDirectory(source, Dir("sink"), new() { SyncCompare = SyncCompareMode.Contents }).Files == 1, "explicit content comparison");
    if (OperatingSystem.IsWindows())
    {
        var known = ReFS.CaptureManifest(Dir("sink"));
        File.Move(original, Dir("old"));
        File.Copy(Dir("old"), original);
        Assert(ReFS.SyncDirectory(source, Dir("sink"), new() { SyncCompare = SyncCompareMode.FileId, KnownDestination = known }).Files == 1, "destination identity change");
        var dependency = SharedDependencies.ReadOnly("shared", source);
        using var mount = SharedDependencies.Declare(dependency).Mount(Dir("sink"), "shared");
        Assert(File.ReadAllText(Path.Combine(Dir("sink"), "shared", "a")) == "hello", "declared junction");
    }
}
finally { ReFS.DeleteDirectory(root); }

static void Assert(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
