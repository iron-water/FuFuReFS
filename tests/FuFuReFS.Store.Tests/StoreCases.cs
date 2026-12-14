using System.Diagnostics;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>Small, self-contained checks for SnapshotStore. The caller owns and deletes <c>root</c>.</summary>
public static class StoreCases
{
    public static void Run(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A temporary root is required.", nameof(root));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        string run = Directory.CreateDirectory(Path.Combine(root, "store-cases-" + Guid.NewGuid().ToString("N"))).FullName;
        GenerationAndReopen(Case(run, "generation"));
        SameTimestamp(Case(run, "same-mtime"));
        AddAndDelete(Case(run, "add-delete"));
        SwapFileAndDirectory(Case(run, "swap"));
        Links(Case(run, "links"));
        HistoryDiffAndRestore(Case(run, "restore"));
        ThreePolicies(Case(run, "policies"));
        StaleExpected(Case(run, "stale"));
        ConcurrentBranches(Case(run, "concurrent"));
        AttachSafety(Case(run, "attach"));
        Cancellation(Case(run, "cancel"));
        Check(true, "all SnapshotStore cases");
    }

    private static void GenerationAndReopen(string caseDir)
    {
        string source = NewSource(caseDir);
        string storeRoot = Path.Combine(caseDir, "store");
        var store = SnapshotStore.Open(storeRoot);
        var seed = store.Initialize("main", source);
        Check(seed.Value.Length != 0, "initialize returns a generation id");
        Check(store.Head("main") == seed, "initialize points the branch at the new generation");

        var manifest = store.Manifest(seed);
        Check(manifest.FileCount == 2 && manifest.DirectoryCount == 1, "manifest counts sample files and directory");
        Check(manifest.GetEntry("alpha.txt") is { Kind: EntryKind.File, Length: 5 }, "manifest records regular file metadata");
        Check(manifest.GetEntry(Path.Combine("nested", "beta.txt")) is { Kind: EntryKind.File, Length: 4 }, "manifest records nested file metadata");

        string work = Path.Combine(caseDir, "work");
        using (var ws = store.Fork("main", work))
        {
            Check(Path.GetFullPath(ws.Root) == Path.GetFullPath(work), "fork materializes at the requested directory");
            Check(ws.Base == seed && ws.Current == seed, "fork starts at the branch head");
            Check(File.ReadAllText(Path.Combine(work, "alpha.txt")) == "alpha", "fork restores file contents");
            Check(File.ReadAllText(Path.Combine(work, "nested", "beta.txt")) == "beta", "fork restores nested contents");
            File.WriteAllText(Path.Combine(work, "alpha.txt"), "alpha-2");
            var checkpoint = ws.Checkpoint();
            Check(checkpoint.Id != seed && ws.Current == checkpoint.Id, "checkpoint advances the workspace head");
            var publish = store.Publish(ws, "main", seed);
            Check(publish.Published && publish.Head == checkpoint.Id, "publish advances the branch");
            Check(store.Head("main") == checkpoint.Id, "published head is visible");
        }

        var reopened = SnapshotStore.Open(storeRoot);
        Check(reopened.Head("main") == store.Head("main"), "reopen preserves the branch head");
        Check(reopened.Manifest(store.Head("main")).GetEntry("alpha.txt") is { Length: 7 }, "reopen preserves published content metadata");
        using var reopenedWs = reopened.OpenWorkspace(work);
        Check(reopenedWs.Base == store.Head("main") && reopenedWs.Current == reopenedWs.Base, "OpenWorkspace recovers an existing fork state");
    }

    private static void SameTimestamp(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(source);
        string sourceFile = Path.Combine(source, "data.txt");
        File.WriteAllText(sourceFile, "AAAA");
        File.SetLastWriteTimeUtc(sourceFile, new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        string file = Path.Combine(work, "data.txt");
        var pristine = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "BBBB");
        File.SetLastWriteTimeUtc(file, pristine);
        Check(File.GetLastWriteTimeUtc(file) == pristine && new FileInfo(file).Length == 4, "fixture rewrites the same size with the same mtime");

        var checkpoint = ws.Checkpoint();
        var change = FindChange(ws.Diff(seed, checkpoint.Id), "data.txt");
        Check(change is { Before: not null, After: not null }, "same mtime edit appears in the history diff");
        var beforeHash = store.Manifest(seed).GetEntry("data.txt")?.Sha256;
        var afterHash = store.Manifest(checkpoint.Id).GetEntry("data.txt")?.Sha256;
        Check(beforeHash is { Length: 64 } && afterHash is { Length: 64 } && beforeHash != afterHash,
            "content hash distinguishes a same mtime edit");
    }

    private static void AddAndDelete(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(Path.Combine(source, "dir"));
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(source, "remove.txt"), "remove");
        File.WriteAllText(Path.Combine(source, "dir", "old.txt"), "old");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        File.WriteAllText(Path.Combine(work, "keep.txt"), "keep-2");
        File.WriteAllText(Path.Combine(work, "new.txt"), "new");
        Directory.CreateDirectory(Path.Combine(work, "newdir"));
        File.WriteAllText(Path.Combine(work, "newdir", "deep.txt"), "deep");
        File.Delete(Path.Combine(work, "remove.txt"));
        File.Delete(Path.Combine(work, "dir", "old.txt"));

        var checkpoint = ws.Checkpoint();
        var diff = ws.Diff(seed, checkpoint.Id);
        Check(FindChange(diff, "keep.txt") is { Before: not null, After: not null }, "changed file appears in the history diff");
        Check(FindChange(diff, "new.txt") is { Before: null, After: not null }, "added file appears in the history diff");
        Check(FindChange(diff, Path.Combine("newdir", "deep.txt")) is { Before: null, After: not null }, "added nested file appears in the history diff");
        Check(FindChange(diff, "remove.txt") is { Before: not null, After: null }, "deleted file appears in the history diff");
        Check(FindChange(diff, Path.Combine("dir", "old.txt")) is { Before: not null, After: null }, "deleted nested file appears in the history diff");

        var publish = store.Publish(ws, "main", seed);
        Check(publish.Published, "add/delete checkpoint publishes");
        var manifest = store.Manifest(publish.Head);
        Check(manifest.GetEntry("new.txt") != null && manifest.GetEntry(Path.Combine("newdir", "deep.txt")) != null,
            "published manifest contains additions");
        Check(manifest.GetEntry("remove.txt") == null && manifest.GetEntry(Path.Combine("dir", "old.txt")) == null,
            "published manifest drops deletions");

        string replay = Path.Combine(caseDir, "replay");
        using var replayed = store.Fork("main", replay);
        Check(File.Exists(Path.Combine(replay, "newdir", "deep.txt")) && !File.Exists(Path.Combine(replay, "remove.txt")),
            "new fork reflects additions and deletions");
    }

    private static void SwapFileAndDirectory(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(Path.Combine(source, "other"));
        File.WriteAllText(Path.Combine(source, "node"), "file-body");
        File.WriteAllText(Path.Combine(source, "other", "inner.txt"), "inner");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        string node = Path.Combine(work, "node");
        string other = Path.Combine(work, "other");
        File.Delete(node);
        Directory.CreateDirectory(node);
        File.WriteAllText(Path.Combine(node, "child.txt"), "child");
        Directory.Delete(other, true);
        File.WriteAllText(other, "now-file");

        var checkpoint = ws.Checkpoint();
        var diff = ws.Diff(seed, checkpoint.Id);
        Check(FindChange(diff, "node") is { Before: { Kind: EntryKind.File }, After: { Kind: EntryKind.Directory } },
            "file to directory replacement appears in the history diff");
        Check(FindChange(diff, "other") is { Before: { Kind: EntryKind.Directory }, After: { Kind: EntryKind.File } },
            "directory to file replacement appears in the history diff");

        var publish = store.Publish(ws, "main", seed);
        Check(publish.Published, "file/directory swap publishes");
        var manifest = store.Manifest(publish.Head);
        Check(manifest.GetEntry("node") is { Kind: EntryKind.Directory } && manifest.GetEntry(Path.Combine("node", "child.txt")) != null,
            "published manifest stores the replacement directory");
        Check(manifest.GetEntry("other") is { Kind: EntryKind.File } && manifest.GetEntry(Path.Combine("other", "inner.txt")) == null,
            "published manifest stores the replacement file and drops old children");

        string replay = Path.Combine(caseDir, "replay");
        using var replayed = store.Fork("main", replay);
        Check(Directory.Exists(Path.Combine(replay, "node")) && File.Exists(Path.Combine(replay, "node", "child.txt")) &&
              File.Exists(Path.Combine(replay, "other")) && !Directory.Exists(Path.Combine(replay, "other")),
            "new fork materializes swapped file and directory kinds");
    }

    private static void Links(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        File.WriteAllText(Path.Combine(source, "target.txt"), "payload");
        File.WriteAllText(Path.Combine(source, "nested", "leaf"), "nested payload");
        bool hasFileLink = TryCreateFileLink(Path.Combine(source, "link-file"), "target.txt");
        bool hasDirectoryLink = TryCreateDirectoryLink(Path.Combine(source, "link-dir"), Path.Combine(source, "nested"));
        if (!hasFileLink && !hasDirectoryLink)
        {
            Console.WriteLine("SKIP store link checks (symbolic links are unavailable for this account)");
            return;
        }

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        var manifest = store.Manifest(seed);
        if (hasFileLink)
            Check(manifest.GetEntry("link-file") is { Kind: EntryKind.FileLink, LinkTarget: { Length: > 0 } },
                "file link is recorded without following its target");
        if (hasDirectoryLink)
            Check(manifest.GetEntry("link-dir") is { Kind: EntryKind.DirectoryLink or EntryKind.Junction, LinkTarget: { Length: > 0 } },
                "directory link is recorded without following its target");

        if (hasDirectoryLink)
        {
            using var pool = new WarmPool(store, "main", new() { Capacity = 1 });
            pool.WarmAsync().GetAwaiter().GetResult();
            using var lease = pool.RentAsync(Path.Combine(caseDir, "moved")).GetAwaiter().GetResult();
            var alias = Path.Combine(lease.Destination, "link-dir", "leaf");
            File.WriteAllText(alias, "through moved link");
            var saved = lease.Workspace.Checkpoint();
            using var content = new StreamReader(store.OpenRead(saved.Id, "nested/leaf"));
            Check(lease.FromWarmPool && saved.ChangedPaths == 1 && content.ReadToEnd() == "through moved link" &&
                File.ReadAllText(Path.Combine(source, "nested", "leaf")) == "nested payload",
                "adopted warm fork tracks writes through the rebased absolute link");
            lease.Workspace.Destroy();
        }
        string hot = hasDirectoryLink ? Path.Combine("link-dir", "leaf") : "link-file";
        using (var early = store.ForkDeferred(seed, Path.Combine(caseDir, "early"), new() { InitialPaths = [hot] }))
        {
            Check(early.PendingFiles == 0 && File.ReadAllText(Path.Combine(early.Root, hot)) ==
                (hasDirectoryLink ? "nested payload" : "payload"), "initial paths crossing a link also have their target bytes");
            early.Destroy();
        }
        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        if (hasFileLink)
        {
            string link = Path.Combine(work, "link-file");
            Check(File.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
                "fork preserves the file link");
        }
        if (hasDirectoryLink)
        {
            string link = Path.Combine(work, "link-dir");
            Check(Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
                "fork preserves the directory link");
        }
    }

    private static void HistoryDiffAndRestore(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "state.txt"), "one");
        File.WriteAllText(Path.Combine(source, "stable.txt"), "stable");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        string file = Path.Combine(work, "state.txt");
        File.WriteAllText(file, "two");
        var second = ws.Checkpoint();
        File.WriteAllText(file, "three");
        var third = ws.Checkpoint();

        var history = ws.Diff(second.Id, third.Id);
        Check(FindChange(history, "state.txt") is { Before: not null, After: not null }, "historical diff sees the later edit");
        Check(FindChange(history, "stable.txt") == null, "historical diff skips unchanged files");

        File.WriteAllText(file, "four");
        var protection = ws.Restore(second.Id);
        Check(ws.Current == second.Id, "restore rewinds the workspace head");
        Check(File.ReadAllText(file) == "two", "restore rewrites file contents");
        Check(protection.Id != second.Id, "restore returns a distinct protection checkpoint");
        var protectedHash = store.Manifest(protection.Id).GetEntry("state.txt")?.Sha256;
        var thirdHash = store.Manifest(third.Id).GetEntry("state.txt")?.Sha256;
        Check(protectedHash is { Length: 64 } && thirdHash is { Length: 64 } && protectedHash != thirdHash,
            "protection checkpoint captures uncheckpointed pre-restore edits");
        Check(FindChange(ws.Diff(third.Id, protection.Id), "state.txt") is { Before: not null, After: not null },
            "protection checkpoint participates in the generation history");
        Check(store.Head("main") == seed, "restore stays local until publish");

        var publish = store.Publish(ws, "main", seed);
        Check(publish.Published && publish.Head == second.Id, "restored checkpoint can be published");
        string replay = Path.Combine(caseDir, "replay");
        using var replayed = store.Fork("main", replay);
        Check(File.ReadAllText(Path.Combine(replay, "state.txt")) == "two", "published restore is visible to a new fork");
    }

    private static void ThreePolicies(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(Path.Combine(source, "cache"));
        Directory.CreateDirectory(Path.Combine(source, "drop"));
        File.WriteAllText(Path.Combine(source, "tracked.txt"), "tracked-1");
        File.WriteAllText(Path.Combine(source, "cache", "blob.bin"), "cached-1");
        File.WriteAllText(Path.Combine(source, "drop", "secret.txt"), "secret-1");
        File.WriteAllText(Path.Combine(source, "note.tmp"), "temp-1");

        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"), new StoreOptions { Policy = Classify });
        var seed = store.Initialize("main", source);
        var seedManifest = store.Manifest(seed);
        Check(seedManifest.GetEntry("tracked.txt") is { Kind: EntryKind.File }, "Track policy snapshots the file");
        Check(seedManifest.GetEntry(Path.Combine("cache", "blob.bin")) is { Kind: EntryKind.File }, "SnapshotOnly policy is present in the snapshot");
        Check(seedManifest.GetEntry("note.tmp") == null, "Exclude policy omits the file from the snapshot");
        Check(seedManifest.GetEntry(Path.Combine("drop", "secret.txt")) == null, "Exclude policy omits nested files from the snapshot");

        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        File.WriteAllText(Path.Combine(work, "tracked.txt"), "tracked-2");
        string scratch = Path.Combine(work, "scratch.tmp");
        File.WriteAllText(scratch, "local");
        string dropLocal = Path.Combine(work, "drop", "local.tmp");
        Directory.CreateDirectory(Path.Combine(work, "drop"));
        File.WriteAllText(dropLocal, "local-drop");
        string cached = Path.Combine(work, "cache", "blob.bin");
        bool hadSnapshotOnly = File.Exists(cached);
        if (hadSnapshotOnly) File.WriteAllText(cached, "cached-2");

        var checkpoint = ws.Checkpoint();
        var publish = store.Publish(ws, "main", seed);
        Check(publish.Published && publish.Head == checkpoint.Id, "filtered workspace publishes");
        Check(File.Exists(scratch) && File.ReadAllText(scratch) == "local", "Exclude file survives publish");
        Check(File.Exists(dropLocal) && File.ReadAllText(dropLocal) == "local-drop", "Exclude file under an excluded directory survives publish");
        Check(File.Exists(cached), "SnapshotOnly file is not deleted");
        var published = store.Manifest(publish.Head);
        Check(published.GetEntry("scratch.tmp") == null && published.GetEntry(Path.Combine("drop", "local.tmp")) == null,
            "Exclude files never enter the generation");
        var seedHash = seedManifest.GetEntry("tracked.txt")?.Sha256;
        var publishedHash = published.GetEntry("tracked.txt")?.Sha256;
        Check(seedHash is { Length: 64 } && publishedHash is { Length: 64 } && seedHash != publishedHash,
            "Track content is updated in the published generation");

        string secondWork = Path.Combine(caseDir, "second-work");
        using (var second = store.Fork("main", secondWork))
        {
            File.WriteAllText(Path.Combine(secondWork, "tracked.txt"), "tracked-3");
            var secondCheckpoint = second.Checkpoint();
            var secondPublish = store.Publish(second, "main", publish.Head);
            Check(secondPublish.Published && secondPublish.Head == secondCheckpoint.Id, "second filtered publish advances the branch");
            var refreshed = ws.RefreshFrom(secondPublish.Head);
            Check(store.GetRevision(refreshed.Current).LogicalParents.SequenceEqual([refreshed.Previous, secondPublish.Head]) &&
                store.FindMergeBase(refreshed.Current, secondPublish.Head) == secondPublish.Head, "clean refresh joins remote history");
        }
        Check(File.ReadAllText(Path.Combine(work, "tracked.txt")) == "tracked-3", "refresh updates tracked content");
        Check(File.Exists(scratch) && File.ReadAllText(scratch) == "local", "refresh does not delete Exclude files");
        Check(File.Exists(dropLocal) && File.ReadAllText(dropLocal) == "local-drop", "refresh does not delete Exclude files below an excluded directory");
        Check(File.Exists(cached), "refresh does not delete SnapshotOnly files");

        string replay = Path.Combine(caseDir, "replay");
        using var replayed = store.Fork("main", replay);
        Check(File.ReadAllText(Path.Combine(replay, "tracked.txt")) == "tracked-3", "new fork sees tracked changes");
        Check(!File.Exists(Path.Combine(replay, "scratch.tmp")), "new fork does not inherit workspace-only Exclude files");
    }

    private static void StaleExpected(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "state.txt"), "seed");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string firstWork = Path.Combine(caseDir, "first-work");
        string secondWork = Path.Combine(caseDir, "second-work");
        using var first = store.Fork("main", firstWork);
        using var second = store.Fork("main", secondWork);

        File.WriteAllText(Path.Combine(firstWork, "state.txt"), "first");
        var firstCheckpoint = first.Checkpoint();
        var firstPublish = store.Publish(first, "main", seed);
        Check(firstPublish.Published && firstPublish.Head == firstCheckpoint.Id, "first expected publish wins");

        File.WriteAllText(Path.Combine(secondWork, "state.txt"), "second");
        var staleCheckpoint = second.Checkpoint();
        var stale = store.Publish(second, "main", seed);
        Check(!stale.Published, "expired expected without merge is rejected");
        Check(stale.Head == firstPublish.Head, "rejected result reports the current head");
        Check(store.Head("main") == firstPublish.Head, "rejected publish leaves the branch head unchanged");
        Check(second.Current == staleCheckpoint.Id && File.ReadAllText(Path.Combine(secondWork, "state.txt")) == "second",
            "rejected publish leaves the workspace untouched");
        Check(store.Manifest(staleCheckpoint.Id).GetEntry("state.txt") is { Kind: EntryKind.File },
            "stale checkpoint remains readable but unpublished");
    }

    private static void ConcurrentBranches(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "shared.txt"), "base");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        store.CreateBranch("feature", seed);
        Check(store.Head("feature") == seed, "new branch starts at the requested generation");

        string mainWork = Path.Combine(caseDir, "main-work");
        string featureWork = Path.Combine(caseDir, "feature-work");
        using var mainWs = store.Fork("main", mainWork);
        using var featureWs = store.Fork("feature", featureWork);
        File.WriteAllText(Path.Combine(mainWork, "main.txt"), "main");
        File.WriteAllText(Path.Combine(featureWork, "feature.txt"), "feature");
        var mainCheckpoint = mainWs.Checkpoint();
        var featureCheckpoint = featureWs.Checkpoint();

        var mainTask = Task.Run(() => store.Publish(mainWs, "main", seed));
        var featureTask = Task.Run(() => store.Publish(featureWs, "feature", seed));
        Task.WaitAll(mainTask, featureTask);
        Check(mainTask.Result.Published && mainTask.Result.Head == mainCheckpoint.Id, "concurrent main publish succeeds");
        Check(featureTask.Result.Published && featureTask.Result.Head == featureCheckpoint.Id, "concurrent feature publish succeeds");
        Check(store.Head("main") == mainCheckpoint.Id && store.Head("feature") == featureCheckpoint.Id,
            "concurrent branch heads stay isolated");
        var mainManifest = store.Manifest(store.Head("main"));
        var featureManifest = store.Manifest(store.Head("feature"));
        Check(mainManifest.GetEntry("main.txt") != null && featureManifest.GetEntry("feature.txt") != null,
            "each branch manifest contains its own addition");
        Check(mainManifest.GetEntry("feature.txt") == null && featureManifest.GetEntry("main.txt") == null,
            "branch manifests do not leak each other's additions");
    }

    private static void AttachSafety(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "seed.txt"), "seed");

        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        string firstDir = Path.Combine(caseDir, "attached-a");
        Directory.CreateDirectory(Path.Combine(firstDir, "keep"));
        string firstMarker = Path.Combine(firstDir, "local.txt");
        File.WriteAllText(firstMarker, "keep-a");
        using (var attached = store.Attach("main", firstDir))
        {
            Check(Path.GetFullPath(attached.Root) == Path.GetFullPath(firstDir), "attach keeps the existing directory");
            Check(attached.Base == seed, "attach starts at the branch head");
            Check(File.ReadAllText(firstMarker) == "keep-a", "attach leaves existing files alone");
        }
        Check(Directory.Exists(firstDir) && File.Exists(firstMarker) && File.ReadAllText(firstMarker) == "keep-a",
            "Dispose releases the lease without deleting an attached directory");

        string secondDir = Path.Combine(caseDir, "attached-b");
        Directory.CreateDirectory(secondDir);
        string secondMarker = Path.Combine(secondDir, "local.txt");
        File.WriteAllText(secondMarker, "keep-b");
        var destroyed = store.Attach("main", secondDir);
        destroyed.Destroy();
        Check(Directory.Exists(secondDir) && File.Exists(secondMarker) && File.ReadAllText(secondMarker) == "keep-b",
            "Destroy never deletes an attached directory");
        Check(store.Head("main") == seed, "attach and destroy do not move the branch");
    }

    private static void Cancellation(string caseDir)
    {
        string source = NewSource(caseDir);
        var store = NewStore(caseDir);
        var seed = store.Initialize("main", source);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Reject<OperationCanceledException>(() => store.Initialize("cancelled", source, cts.Token));
        string canceledWork = Path.Combine(caseDir, "cancelled-work");
        Reject<OperationCanceledException>(() => store.Fork("main", canceledWork, cts.Token));
        Check(!Directory.Exists(canceledWork), "cancelled fork leaves no destination");

        string work = Path.Combine(caseDir, "work");
        using var ws = store.Fork("main", work);
        File.WriteAllText(Path.Combine(work, "alpha.txt"), "changed");
        var current = ws.Current;
        Reject<OperationCanceledException>(() => ws.Checkpoint(cts.Token));
        Check(ws.Current == current, "cancelled checkpoint does not advance the workspace");
        Reject<OperationCanceledException>(() => store.Publish(ws, "main", seed, null, cts.Token));
        Check(store.Head("main") == seed, "cancelled publish does not move the branch");

        string attachDir = Path.Combine(caseDir, "attach-cancel");
        Directory.CreateDirectory(attachDir);
        Reject<OperationCanceledException>(() => store.Attach("main", attachDir, cts.Token));
    }

    private static SnapshotStore NewStore(string caseDir, StoreOptions? options = null) =>
        SnapshotStore.Open(Path.Combine(caseDir, "store"), options);

    private static string Case(string parent, string name) =>
        Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    private static string NewSource(string caseDir)
    {
        string source = Path.Combine(caseDir, "source");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        File.WriteAllText(Path.Combine(source, "alpha.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "nested", "beta.txt"), "beta");
        return source;
    }

    private static EntryPolicy Classify(string path)
    {
        string normalized = path.Replace('\\', '/').Trim('/');
        bool Inside(string name) =>
            normalized.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("/" + name + "/", StringComparison.OrdinalIgnoreCase);
        if (normalized.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || Inside("drop")) return EntryPolicy.Exclude;
        if (Inside("cache")) return EntryPolicy.SnapshotOnly;
        return EntryPolicy.Track;
    }

    private static TreeChange? FindChange(IReadOnlyList<TreeChange> changes, string relativePath)
    {
        string wanted = relativePath.Replace('\\', '/');
        foreach (var change in changes)
            if (string.Equals(change.RelativePath.Replace('\\', '/'), wanted, StringComparison.OrdinalIgnoreCase))
                return change;
        return null;
    }

    private static bool TryCreateFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(link, target);
                return true;
            }
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = "/d /v:off /c mklink /J \"%STORE_LINK%\" \"%STORE_TARGET%\""
            };
            start.Environment["STORE_LINK"] = link;
            start.Environment["STORE_TARGET"] = target;
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit();
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("StoreCases: " + label);
        Console.WriteLine("PASS " + label);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (AggregateException e) when (e.Flatten().InnerExceptions.All(inner => inner is T)) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
