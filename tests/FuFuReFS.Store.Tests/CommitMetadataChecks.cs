using System.Text;
using FuFuReFS.Store;

/// <summary>
/// Commit metadata and audit regressions: what a ChangeSet, a workspace checkpoint and a three-way merge
/// record in the generation manifest, the strict length and character limits, that the record survives a
/// reopen, a compaction and a history truncation, that manifests without the member still read back clean,
/// the change statistics computed from manifests, and the paged audit listing. The caller owns and deletes
/// <c>root</c>, which must not exist yet.
/// </summary>
internal static class CommitMetadataChecks
{
    internal static void Run(string root)
    {
        string basis = Directory.CreateDirectory(root).FullName;
        Console.WriteLine("INFO commit metadata checks");
        ChangeSetAnnotations(Path.Combine(basis, "changes"));
        StrictLimits(Path.Combine(basis, "limits"));
        CheckpointAnnotations(Path.Combine(basis, "checkpoints"));
        MergeAnnotations(Path.Combine(basis, "merge"));
        Statistics(Path.Combine(basis, "statistics"));
        AuditListing(Path.Combine(basis, "audit"));
        FileHistoryAnnotations(Path.Combine(basis, "file-history"));
        TruncationAndMissingManifest(Path.Combine(basis, "damage"));
    }

    private static void ChangeSetAnnotations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "bravo");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);
        Check(store.GetRevision(seed).Commit == null && store.GetCommitMetadata(seed) == null,
            "a generation committed without metadata reports none");
        Check(store.GetCommit(seed).Metadata == null && store.GetCommit(seed).Statistics == null,
            "a commit record without statistics asked for carries no statistics");

        var metadata = new CommitMetadata
        {
            Caller = "agent/7",
            Message = "Add greeting\n\nwith a second paragraph.",
            Origin = "workspace:main",
            CorrelationId = "corr-1"
        };
        GenerationId head;
        using (var batch = store.BeginChanges("main", seed))
        {
            batch.Metadata = metadata;
            batch.Write("greeting.txt", Utf8("hello"));
            var published = batch.Commit();
            Check(published.Published && published.Head != seed && store.Head("main") == published.Head,
                "an annotated batch publishes one new head");
            Check(batch.Metadata == metadata, "the batch keeps reporting the metadata it was given");
            head = published.Head;
        }
        var info = store.GetRevision(head);
        Check(info.Commit == metadata && store.GetCommitMetadata(head) == metadata,
            "caller, message, origin and correlation id are stored in the generation manifest");
        Check(info.Depth == 1 && info.StorageParent == seed && info.LogicalParents.SequenceEqual(new[] { seed }) &&
            !info.HistoryTruncated, "the annotated generation is still one ordinary v2 delta on the expected head");
        Check(store.Manifest(head).GetEntry("greeting.txt") != null, "the annotated manifest replays into a tree");
        Check(store.GetCommit(head).Metadata == metadata && store.GetCommit(head).Statistics == null &&
            store.GetCommit(head, statistics: true).Statistics is { Complete: true, Added: 1, FilesAdded: 1, BytesAdded: 5 },
            "one call returns the revision, its metadata and its change statistics");

        Check(metadata == new CommitMetadata
            {
                Caller = "agent/7",
                Message = "Add greeting\n\nwith a second paragraph.",
                Origin = "workspace:main",
                CorrelationId = "corr-1"
            }, "metadata compares by value, so a round-tripped record equals the one that was stored");
        Check(metadata with { Caller = "other" } != metadata, "every field takes part in that comparison");

        var reopened = SnapshotStore.Open(db);
        Check(reopened.Head("main") == head && reopened.GetRevision(head).Commit == metadata,
            "the metadata survives closing and reopening the store");
        Check(reopened.GetRevision(reopened.Head("main")).LogicalParents.SequenceEqual(new[] { seed }),
            "the reopened store still replays the annotated delta");

        using (var second = store.BeginChanges("main", head))
        {
            second.Write("greeting.txt", Utf8("hello again"));
            var next = second.Commit();
            Check(next.Published && store.GetRevision(next.Head).Commit == null,
                "a later batch without metadata records none and inherits nothing");
        }

        using var rejected = store.BeginChanges("main", store.Head("main"));
        Expect<ArgumentException>(() => rejected.Metadata = new CommitMetadata { Caller = "" }, "an empty field is rejected");
        Expect<ArgumentException>(() => rejected.Metadata = new CommitMetadata(), "empty metadata is rejected");
        Check(rejected.Metadata == null, "a rejected assignment leaves the batch without metadata");
        rejected.Metadata = metadata;
        rejected.Metadata = null;
        Check(rejected.Metadata == null, "assigning null clears the metadata");
        rejected.Dispose();
        Check(store.GetRevision(store.Head("main")).Commit == null && store.Head("main") != seed,
            "an abandoned batch without operations records nothing");

        // The branch-bound logical workspace commits through its own path, which has to forward as well.
        var logicalMeta = new CommitMetadata { Caller = "agent/7", Origin = "logical", CorrelationId = "corr-2" };
        var logicalHead = store.Head("main");
        using (var logical = store.OpenLogicalWorkspace("main"))
        {
            var batch = logical.BeginChanges();
            batch.Metadata = logicalMeta;
            batch.Write("greeting.txt", Utf8("logged"));
            var published = batch.Commit();
            Check(published.Published && published.Head != logicalHead && logical.Head == published.Head,
                "a logical workspace batch publishes one annotated generation");
            Check(store.GetRevision(published.Head).Commit == logicalMeta,
                "the logical workspace commit path forwards the metadata to the manifest");
        }
        var unknown = new GenerationId(Guid.NewGuid().ToString("N"));
        Expect<IOException>(() => store.GetCommitMetadata(unknown), "metadata of an absent manifest is not invented");
        Expect<IOException>(() => store.GetCommitStatistics(unknown), "statistics of an absent manifest are not invented");
        Expect<IOException>(() => store.GetCommit(unknown), "a commit record of an absent manifest is not invented");
    }

    private static void StrictLimits(string root)
    {
        Directory.CreateDirectory(root);
        var exact = new CommitMetadata
        {
            Caller = new string('c', CommitMetadata.MaxCallerBytes),
            Message = new string('m', CommitMetadata.MaxMessageBytes),
            Origin = new string('o', CommitMetadata.MaxOriginBytes),
            CorrelationId = new string('i', CommitMetadata.MaxCorrelationIdBytes)
        };
        Check(ReferenceEquals(exact.Validated(), exact), "values at the exact byte limits are accepted");
        Check(new CommitMetadata { Caller = new string('汉', 42) }.Validated().Caller!.Length == 42,
            "a multibyte identifier inside the byte bound is accepted");
        Reject(new CommitMetadata { Caller = new string('汉', 43) }, "the identifier bound counts UTF-8 bytes, not characters");
        Reject(new CommitMetadata { Caller = new string('c', CommitMetadata.MaxCallerBytes + 1) }, "caller over the bound");
        Reject(new CommitMetadata { Message = new string('m', CommitMetadata.MaxMessageBytes + 1) }, "message over the bound");
        Reject(new CommitMetadata { Origin = new string('o', CommitMetadata.MaxOriginBytes + 1) }, "origin over the bound");
        Reject(new CommitMetadata { CorrelationId = new string('i', CommitMetadata.MaxCorrelationIdBytes + 1) },
            "correlation id over the bound");
        Reject(new CommitMetadata(), "metadata without any field");
        Reject(new CommitMetadata { Caller = "  " }, "a blank caller");
        Reject(new CommitMetadata { Caller = " padded" }, "leading whitespace in an identifier");
        Reject(new CommitMetadata { Origin = "trailing " }, "trailing whitespace in an identifier");
        Reject(new CommitMetadata { CorrelationId = "a\tb" }, "a tab in an identifier");
        Reject(new CommitMetadata { Message = "line\u0001break" }, "a control character in a message");
        Reject(new CommitMetadata { Caller = "agent\u0085name" }, "a C1 control character in an identifier");
        Reject(new CommitMetadata { Caller = "lone\ud800surrogate" }, "a lone surrogate");
        var layout = new CommitMetadata { Message = "line one\r\nline two\tindented" };
        Check(layout.Validated().Message == layout.Message, "a message may contain line breaks and tabs");
        var padded = new CommitMetadata { Message = " keeps its own edges " };
        Check(padded.Validated().Message == " keeps its own edges ", "a message is stored verbatim, never trimmed");
        var only = new CommitMetadata { CorrelationId = "only" };
        Check(only.Validated() == only, "one present field is enough");
    }

    private static void CheckpointAnnotations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "one");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db, new() { CompactEvery = 2 });
        var seed = store.Initialize("main", source);
        using var ws = store.Fork("main", Path.Combine(root, "work"));
        var metadata = new CommitMetadata
        {
            Caller = "operator", Origin = "workspace", CorrelationId = "ckpt-1", Message = "edit a.txt"
        };
        File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "two");
        var saved = ws.Checkpoint(metadata: metadata);
        Check(ws.Current == saved.Id && store.GetRevision(saved.Id).Commit == metadata,
            "a workspace checkpoint records its metadata");
        var published = store.Publish(ws, "main", seed);
        Check(published.Published && store.Head("main") == saved.Id &&
            store.GetRevision(store.Head("main")).Commit == metadata,
            "publishing an annotated checkpoint keeps the metadata on the branch head");

        File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "three");
        var plain = ws.Checkpoint();
        var plainInfo = store.GetRevision(plain.Id);
        Check(plainInfo.Commit == null, "a checkpoint without metadata records none");
        Check(plainInfo is { Depth: 0, StorageParent: null } && plainInfo.LogicalParents.SequenceEqual(new[] { saved.Id }),
            "the unannotated checkpoint still compacts into a root with one logical parent");
        Check(store.GetCommit(plain.Id, statistics: true).Statistics is
            { Complete: true, Basis: var basis, Modified: 1, FilesModified: 1 } && basis == saved.Id,
            "a compacted generation counts against its logical parent");

        ws.Destroy();
        var reopened = SnapshotStore.Open(db, new() { CompactEvery = 2 });
        Check(reopened.GetRevision(saved.Id).Commit == metadata && reopened.GetRevision(plain.Id).Commit == null,
            "checkpoint metadata survives a reopen");
    }

    private static void MergeAnnotations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "base");
        File.WriteAllText(Path.Combine(source, "b.txt"), "base");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        var main = store.BeginChanges("main", seed);
        main.Write("a.txt", Utf8("main"));
        var mainHead = main.Commit();
        store.CreateBranch("side", seed);
        var side = store.BeginChanges("side", seed);
        side.Write("b.txt", Utf8("side"));
        side.Commit();

        var audit = new CommitMetadata
        {
            Caller = "merge-bot", Origin = "merge:side", CorrelationId = "merge-1", Message = "merge side into main"
        };
        var rules = new MergeRules().Add("**", MergeStrategy.Theirs);
        rules.AuditMetadata = audit;
        Check(rules.AuditMetadata == audit, "merge rules expose the audit metadata they carry");
        var merged = store.MergeBranches("side", "main", mainHead.Head, rules);
        Check(merged.Published && merged.Head != mainHead.Head, "a three-way merge publishes a merge generation");
        var info = store.GetRevision(merged.Head);
        Check(info.LogicalParents.Count == 2 && info.Commit == audit,
            "the merge generation records the audit metadata of the rules it was merged with");
        Check(store.Manifest(merged.Head).FileCount == 2, "the annotated merge manifest replays into a tree");

        var bare = new MergeRules().Add("**", MergeStrategy.Theirs);
        store.CreateBranch("plain", seed);
        var plainSide = store.BeginChanges("plain", seed);
        plainSide.Write("b.txt", Utf8("plain"));
        plainSide.Commit();
        var mainAgain = store.BeginChanges("main", store.Head("main"));
        mainAgain.Write("a.txt", Utf8("main again"));
        var mainAgainHead = mainAgain.Commit();
        var unannotated = store.MergeBranches("plain", "main", mainAgainHead.Head, bare);
        Check(unannotated.Published && unannotated.Head != mainAgainHead.Head &&
            store.GetRevision(unannotated.Head).Commit == null,
            "rules without audit metadata produce an unannotated merge generation");

        store.CreateBranch("ff-src", seed);
        var ffSource = store.BeginChanges("ff-src", seed);
        var sourceMeta = new CommitMetadata { Caller = "fast-forward", CorrelationId = "ff-1" };
        ffSource.Metadata = sourceMeta;
        ffSource.Write("c.txt", Utf8("c"));
        var ffHead = ffSource.Commit();
        store.CreateBranch("ff-dst", seed);
        var forwarded = store.MergeBranches("ff-src", "ff-dst", seed);
        Check(forwarded.Published && forwarded.Head == ffHead.Head, "a fast-forward publishes the source generation");
        Check(store.GetRevision(forwarded.Head).Commit == sourceMeta,
            "a fast-forward keeps the source generation's own metadata instead of replacing it");
        Expect<ArgumentException>(() => new MergeRules().AuditMetadata = new CommitMetadata { Origin = "" },
            "merge rules reject invalid audit metadata");
        Check(new MergeRules().AuditMetadata == null, "merge rules carry no audit metadata by default");
    }

    private static void Statistics(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "dir"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "12345");
        File.WriteAllText(Path.Combine(source, "b.txt"), "1234567");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        var rootStats = store.GetCommitStatistics(seed);
        Check(rootStats is { Complete: true, Basis: null, Added: 3, Modified: 0, Deleted: 0, FilesAdded: 2, BytesAdded: 12 },
            "the root generation counts every entry against the empty tree");

        using (var batch = store.BeginChanges("main", seed))
        {
            batch.Metadata = new CommitMetadata { Caller = "stats", CorrelationId = "stat-1" };
            batch.Write("a.txt", Utf8("1234567890"));
            batch.Write("c.txt", Utf8("xyz"));
            batch.Delete("b.txt");
            var changed = batch.Commit();
            var statistics = store.GetCommitStatistics(changed.Head);
            Check(statistics is
                {
                    Complete: true, Added: 1, Modified: 1, Deleted: 1, FilesAdded: 1, FilesModified: 1, FilesDeleted: 1,
                    BytesAdded: 13, BytesRemoved: 12, NetBytes: 1, Changed: 3
                } && statistics.Basis == seed,
                "statistics count added, modified and deleted files with both byte totals");
            Check(store.GetCommitStatistics(changed.Head, default) == statistics, "statistics are deterministic");
        }

        var head = store.Head("main");
        using (var batch = store.BeginChanges("main", head))
        {
            batch.CreateDirectory("dir2");
            batch.Write(Path.Combine("dir2", "d.txt"), Utf8("1234"));
            var created = batch.Commit();
            Check(store.GetCommitStatistics(created.Head) is
                { Complete: true, Added: 2, FilesAdded: 1, Modified: 0, Deleted: 0, BytesAdded: 4, BytesRemoved: 0 },
                "a created directory counts as an entry next to its new file");
            head = created.Head;
        }

        using (var batch = store.BeginChanges("main", head))
        {
            batch.Delete("c.txt");
            batch.CreateDirectory("c.txt");
            var replaced = batch.Commit();
            Check(store.GetCommitStatistics(replaced.Head) is
                { Complete: true, Added: 0, Modified: 1, Deleted: 0, FilesModified: 1, BytesAdded: 0, BytesRemoved: 3 },
                "a file replaced by a directory is one modified entry with the old bytes removed");
        }

        // Compaction rewrites the manifest as a full root; statistics keep comparing logical parents.
        var compact = SnapshotStore.Open(Path.Combine(root, "compact"), new() { CompactEvery = 2 });
        var compactSeed = compact.Initialize("main", source);
        using (var ws = compact.Fork("main", Path.Combine(root, "compact-work")))
        {
            File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "changed");
            var first = ws.Checkpoint();
            Check(compact.GetCommitStatistics(first.Id) is { Complete: true, Modified: 1, FilesModified: 1, Basis: var firstBasis } &&
                firstBasis == compactSeed, "a delta checkpoint diffed against its parent counts the edited file once");
            File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "changed again");
            var second = ws.Checkpoint();
            var info = compact.GetRevision(second.Id);
            Check(info is { Depth: 0, StorageParent: null } && info.LogicalParents.SequenceEqual(new[] { first.Id }),
                "the second checkpoint compacts into a root");
            var statistics = compact.GetCommitStatistics(second.Id);
            Check(statistics is { Complete: true, Added: 0, Modified: 1, Deleted: 0, FilesModified: 1, Basis: var basis } &&
                basis == first.Id, "statistics of a compacted generation compare against its logical parent");
            ws.Destroy();
        }
    }

    private static void AuditListing(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "seed");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        var first = Annotate(store, seed, "alice", "corr-1", "one");
        var second = Annotate(store, first, "bob", "corr-2", "two");
        var third = Annotate(store, second, "alice", "corr-1", "three");

        var page = store.ListCommits("main");
        Check(page.Commits.Count == 3 && page.Stop == HistoryStop.Root && page.Inspected == 4 && page.Resume == null,
            "the audit trail lists annotated generations and stops at the root");
        Check(page.Commits[0].Id == third && page.Commits[0].Metadata!.Caller == "alice" &&
            page.Commits[0].Metadata!.Message == "three" && page.Commits[0].Statistics == null,
            "the newest annotated generation comes first without statistics by default");
        Check(page.Commits[1].Id == second && page.Commits[2].Id == first && page.Commits[2].Metadata!.Origin == "audit",
            "rows keep the walk order and carry every metadata field");

        var all = store.ListCommits("main", new() { IncludeUnannotated = true });
        Check(all.Commits.Count == 4 && all.Commits[3].Id == seed && all.Commits[3].Metadata == null,
            "unannotated generations are listed only when asked for");

        var correlated = store.ListCommits("main", new() { CorrelationId = "corr-1" });
        Check(correlated.Commits.Count == 2 && correlated.Commits.All(c => c.Metadata!.CorrelationId == "corr-1") &&
            correlated.Inspected == 4, "the correlation filter returns both commits of one operation");
        var caller = store.ListCommits("main", new() { Caller = "bob" });
        Check(caller.Commits.Count == 1 && caller.Commits[0].Id == second, "the caller filter matches ordinally");
        var combined = store.ListCommits("main", new() { Caller = "alice", CorrelationId = "corr-2" });
        Check(combined.Commits.Count == 0 && combined.Stop == HistoryStop.Root && combined.Inspected == 4,
            "filters combine and an unmatched filter still reports the end of the walk");
        var origin = store.ListCommits("main", new() { Origin = "audit" });
        Check(origin.Commits.Count == 3, "the origin filter matches every annotated generation");

        var limited = store.ListCommits("main", new() { Limit = 1, IncludeStatistics = true });
        Check(limited.Commits.Count == 1 && limited.Commits[0].Id == third &&
            limited.Commits[0].Statistics is { Complete: true, Modified: 1, FilesModified: 1 },
            "a limited page returns the newest row with its statistics");
        Check(limited.Resume == second && limited.Stop == HistoryStop.Limit && limited.Inspected == 2,
            "the page resumes at the first generation it did not return");
        var continued = store.ListCommits("main", new() { Limit = 1, ContinueFrom = limited.Resume });
        Check(continued.Commits.Count == 1 && continued.Commits[0].Id == second && continued.Resume == first &&
            continued.Stop == HistoryStop.Limit, "resume continues the walk without repeating a row");
        var last = store.ListCommits("main", new() { Limit = 1, ContinueFrom = continued.Resume });
        Check(last.Commits.Count == 1 && last.Commits[0].Id == first && last.Stop == HistoryStop.Root &&
            last.Resume == null && last.Inspected == 2, "the final page reaches the root and reports it");
        var bounded = store.ListCommits("main", new() { MaxGenerations = 2, IncludeUnannotated = true });
        Check(bounded.Commits.Count == 2 && bounded.Resume == first && bounded.Stop == HistoryStop.Limit &&
            bounded.Inspected == 2, "the inspected bound stops the walk and reports the resume point");
        var fromHead = store.ListCommits(second);
        Check(fromHead.Commits.Count == 2 && fromHead.Commits[0].Id == second && fromHead.Commits[1].Id == first,
            "the generation overload walks from the requested head");
        Expect<ArgumentOutOfRangeException>(() => store.ListCommits("main", new() { MaxGenerations = 0 }),
            "a non-positive inspected bound is rejected");
        Expect<ArgumentOutOfRangeException>(() => store.ListCommits("main", new() { Limit = -1 }),
            "a negative row bound is rejected");
        Expect<ArgumentException>(() => store.ListCommits("main", new() { Caller = " " }),
            "a blank audit filter is rejected");
    }

    private static void FileHistoryAnnotations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "one");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        var firstMeta = new CommitMetadata { Caller = "alice", Message = "first", CorrelationId = "fh-1" };
        var secondMeta = new CommitMetadata { Caller = "bob", Message = "second", CorrelationId = "fh-2" };
        var first = Rewrite(store, seed, firstMeta, "two");
        var second = Rewrite(store, first, secondMeta, "four");

        var history = store.GetFileHistory("main", "a.txt");
        Check(history.Versions.Count == 3 && history.Versions[0].Commit == secondMeta &&
            history.Versions[1].Commit == firstMeta && history.Versions[2].Commit == null,
            "file history carries the end of the timeline");
        Check(history.Versions[0].Generation == second && history.Versions[1].Generation == first &&
            history.Versions[2].Generation == seed, "file history keeps the generation of every annotated version");
        var contents = store.GetFileContents("main", "a.txt");
        Check(contents.Versions.Count == 3 && contents.Versions[0].Commit == secondMeta &&
            contents.Versions[1].Commit == firstMeta && contents.Versions[2].Commit == null,
            "content versions carry the same audit metadata");
        var generations = store.ListGenerations("main");
        Check(generations.Generations.Count == 3 && generations.Generations[0].Commit == secondMeta &&
            generations.Generations[1].Commit == firstMeta && generations.Generations[2].Commit == null,
            "the generation listing reports the metadata of every row");
        var untouched = store.GetFileHistory("main", "b.txt");
        Check(untouched.Versions.All(v => v.Entry == null), "a path that never existed has no annotated version");
    }

    private static void TruncationAndMissingManifest(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "one");
        File.WriteAllText(Path.Combine(source, "b.txt"), "two");
        var store = SnapshotStore.Open(Path.Combine(root, "truncate"));
        var seed = store.Initialize("main", source);
        var metadata = new CommitMetadata { Caller = "alice", Origin = "cli", CorrelationId = "cut-1" };
        var head = Rewrite(store, seed, metadata, "three");
        var report = store.CollectGarbage(new() { CurrentOnly = true });
        var info = store.GetRevision(head);
        Check(report.TruncatedSnapshots >= 1 && info.HistoryTruncated && info.Depth == 0 && info.StorageParent == null,
            "explicit collection truncates the annotated generation into a root");
        Check(info.Commit == metadata && store.GetCommitMetadata(head) == metadata,
            "rewriting a manifest for truncation keeps the audit metadata");
        Check(store.GetCommitStatistics(head) is { Complete: true, Basis: null, Added: 2, FilesAdded: 2, BytesAdded: 8 },
            "a truncated root counts its whole tree against the empty tree");

        var damaged = SnapshotStore.Open(Path.Combine(root, "damaged"));
        var damagedSeed = damaged.Initialize("main", source);
        var middle = damaged.BeginChanges("main", damagedSeed);
        middle.Metadata = new CommitMetadata { Caller = "alice", CorrelationId = "damaged-1" };
        middle.Write("a.txt", Utf8("first"));
        var middleHead = middle.Commit();
        var latest = damaged.BeginChanges("main", middleHead.Head);
        latest.Write("a.txt", Utf8("second"));
        var latestHead = latest.Commit();
        string manifest = Path.Combine(damaged.Root, "generations", middleHead.Head.Value, "manifest.bin");
        File.SetAttributes(manifest, File.GetAttributes(manifest) & ~FileAttributes.ReadOnly);
        File.Delete(manifest);
        var statistics = damaged.GetCommitStatistics(latestHead.Head);
        Check(statistics is { Complete: false, Added: 0, Modified: 0, Deleted: 0, FilesAdded: 0, BytesAdded: 0, BytesRemoved: 0 } &&
            statistics.Basis == middleHead.Head, "a missing manifest reports incomplete statistics instead of guessing");
    }

    private static GenerationId Annotate(SnapshotStore store, GenerationId head, string caller, string correlation, string label)
    {
        using var batch = store.BeginChanges("main", head);
        batch.Metadata = new CommitMetadata { Caller = caller, CorrelationId = correlation, Message = label, Origin = "audit" };
        batch.Write("a.txt", Utf8(label + " content"));
        var published = batch.Commit();
        return published.Published ? published.Head : throw new InvalidOperationException("Commit failed: " + label);
    }

    private static GenerationId Rewrite(SnapshotStore store, GenerationId head, CommitMetadata metadata, string content)
    {
        using var batch = store.BeginChanges("main", head);
        batch.Metadata = metadata;
        batch.Write("a.txt", Utf8(content));
        var published = batch.Commit();
        return published.Published ? published.Head : throw new InvalidOperationException("Commit failed.");
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static void Reject(CommitMetadata metadata, string name) =>
        Expect<ArgumentException>(() => metadata.Validated(), name);

    private static void Expect<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception e) { throw new InvalidOperationException($"{name} (threw {e.GetType().Name})", e); }
        throw new InvalidOperationException(name + " (no exception)");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
}
