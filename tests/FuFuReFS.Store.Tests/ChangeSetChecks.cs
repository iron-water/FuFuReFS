using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// File-transaction regressions restricted to SnapshotStore.BeginChanges and ChangeSet: ordered operations,
/// copy-then-edit isolation, moves, directories, frozen caller buffers, rejected-batch atomicity, stale-head
/// races, cancellation, path policies, quotas, collection and damaged owner payloads. The caller owns and
/// deletes <c>root</c>, which must not exist yet. Byte-range limits and large payloads are covered elsewhere.
/// </summary>
internal static class ChangeSetChecks
{
    public static void Run(string root, bool refs)
    {
        string basis = Directory.CreateDirectory(root).FullName;
        Console.WriteLine($"INFO change set checks native={refs}");
        OrderedOperations(Path.Combine(basis, "ordered"));
        NameOperations(Path.Combine(basis, "names"));
        FrozenBuffers(Path.Combine(basis, "buffers"));
        RejectedBatches(Path.Combine(basis, "rejected"));
        RacesAndCancellation(Path.Combine(basis, "races"));
        PoliciesAndQuotas(Path.Combine(basis, "policy"));
        GarbageCollection(Path.Combine(basis, "gc"));
        DamagedSources(Path.Combine(basis, "damage"));
    }

    private static void OrderedOperations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "dir"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "dir", "x.txt"), "one");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);

        var batch = store.BeginChanges("main", seed);
        batch.CreateDirectory("new");
        batch.CreateDirectory(Path.Combine("new", "inner"));
        batch.Write(Path.Combine("new", "first.txt"), Utf8("hello world"));
        batch.ReplaceRange(Path.Combine("new", "first.txt"), 6, 5, Utf8("there"));
        batch.Write(Path.Combine("new", "inner", "deep.txt"), Utf8("deep"));
        batch.Write("temporary.txt", Utf8("temp"));
        batch.Delete("temporary.txt");
        batch.Delete("a.txt");
        batch.Write("a.txt", Utf8("reborn"));
        batch.Write(Path.Combine("dir", "x.txt"), Utf8("0123456789"));
        batch.ReplaceRange(Path.Combine("dir", "x.txt"), 4, 2, Utf8("XY"));
        batch.ReplaceRange(Path.Combine("dir", "x.txt"), 2, 4, Utf8("++"));
        var published = batch.Commit();
        Check(published.Published && published.Head != seed && store.Head("main") == published.Head,
            "an ordered batch publishes one new head");
        var manifest = store.Manifest(published.Head);
        Check(manifest.FileCount == 4 && manifest.DirectoryCount == 3 && manifest.LogicalBytes == 29,
            "the batch view counts each created, replaced and removed entry once");
        Check(manifest.GetEntry("temporary.txt") == null, "an entry written and deleted in one batch stays absent");
        ExpectFile(store, published.Head, Path.Combine("new", "first.txt"), "hello there");
        ExpectFile(store, published.Head, Path.Combine("new", "inner", "deep.txt"), "deep");
        ExpectFile(store, published.Head, "a.txt", "reborn");
        ExpectFile(store, published.Head, Path.Combine("dir", "x.txt"), "01++6789");
        var revision = store.GetRevision(published.Head);
        Check(revision.Depth == 1 && revision.StorageParent == seed && revision.LogicalParents.SequenceEqual(new[] { seed }),
            "the published generation is one delta on the expected head");

        var second = store.BeginChanges("main", published.Head);
        second.Delete("dir", recursive: true);
        second.CreateDirectory("dir");
        second.Write(Path.Combine("dir", "x.txt"), Utf8("two"));
        second.ReplaceRange(Path.Combine("new", "first.txt"), 6, 5, Utf8("again"));
        var next = second.Commit();
        Check(next.Published && next.Head != published.Head, "a later batch starts from the committed view");
        ExpectFile(store, next.Head, Path.Combine("dir", "x.txt"), "two");
        ExpectFile(store, next.Head, Path.Combine("new", "first.txt"), "hello again");

        var backwards = store.BeginChanges("main", next.Head);
        backwards.Write(Path.Combine("later", "child", "f.txt"), Utf8("x"));
        backwards.CreateDirectory("later");
        Check(Capture(() => backwards.Commit()) is DirectoryNotFoundException && store.Head("main") == next.Head &&
            store.Manifest(next.Head).GetEntry("later") == null, "a child operation requires its directory earlier in the batch");
        Check(!HasStaging(db) && GenerationDirectories(db).Length == 3, "the rejected batch leaves no staging tree");
    }

    private static void NameOperations(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "tree", "sub"));
        Directory.CreateDirectory(Path.Combine(source, "other"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "tree", "one.txt"), "one");
        File.WriteAllText(Path.Combine(source, "tree", "sub", "two.txt"), "two");
        File.WriteAllText(Path.Combine(source, "other", "keep.txt"), "other");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);

        var copies = store.BeginChanges("main", seed);
        copies.Copy("a.txt", "copy.txt");
        copies.Write("copy.txt", Utf8("edited copy"));
        copies.Copy("a.txt", "keep.txt");
        copies.Write("a.txt", Utf8("edited source"));
        copies.Copy("tree", "clone");
        copies.Write(Path.Combine("tree", "one.txt"), Utf8("changed source"));
        copies.ReplaceRange(Path.Combine("clone", "sub", "two.txt"), 1, 1, Utf8("W"));
        copies.Write("fresh.txt", Utf8("abcdef"));
        copies.Copy("fresh.txt", "fresh-copy.txt");
        copies.ReplaceRange("fresh-copy.txt", 2, 2, Utf8("ZZ"));
        var published = copies.Commit();
        Check(published.Published && store.Manifest(published.Head).FileCount == 10,
            "a copied name keeps its own recipe when either side is edited");
        ExpectFile(store, published.Head, "copy.txt", "edited copy");
        ExpectFile(store, published.Head, "keep.txt", "alpha");
        ExpectFile(store, published.Head, "a.txt", "edited source");
        ExpectFile(store, published.Head, Path.Combine("tree", "one.txt"), "changed source");
        ExpectFile(store, published.Head, Path.Combine("clone", "one.txt"), "one");
        ExpectFile(store, published.Head, Path.Combine("tree", "sub", "two.txt"), "two");
        ExpectFile(store, published.Head, Path.Combine("clone", "sub", "two.txt"), "tWo");
        ExpectFile(store, published.Head, "fresh.txt", "abcdef");
        ExpectFile(store, published.Head, "fresh-copy.txt", "abZZef");

        var moves = store.BeginChanges("main", published.Head);
        moves.Move("copy.txt", "moved-copy.txt");
        moves.Move("clone", Path.Combine("other", "relocated"));
        moves.Copy(Path.Combine("other", "relocated"), "second-copy");
        moves.Move(Path.Combine("other", "relocated", "one.txt"), "final.txt");
        moves.Write("final.txt", Utf8("moved edited"));
        moves.Write(Path.Combine("second-copy", "sub", "two.txt"), Utf8("second"));
        moves.Write(Path.Combine("other", "relocated", "sub", "two.txt"), Utf8("first"));
        var moved = moves.Commit();
        Check(moved.Published && store.Manifest(moved.Head).FileCount == 12,
            "moves and subtree copies leave every surviving file exactly once");
        ExpectFile(store, moved.Head, "moved-copy.txt", "edited copy");
        ExpectGone(store, moved.Head, "copy.txt");
        ExpectGone(store, moved.Head, "clone");
        ExpectGone(store, moved.Head, Path.Combine("clone", "sub", "two.txt"));
        ExpectGone(store, moved.Head, Path.Combine("other", "relocated", "one.txt"));
        ExpectDirectory(store, moved.Head, Path.Combine("other", "relocated"));
        ExpectFile(store, moved.Head, "final.txt", "moved edited");
        ExpectFile(store, moved.Head, Path.Combine("other", "relocated", "sub", "two.txt"), "first");
        ExpectFile(store, moved.Head, Path.Combine("second-copy", "one.txt"), "one");
        ExpectFile(store, moved.Head, Path.Combine("second-copy", "sub", "two.txt"), "second");
        ExpectFile(store, moved.Head, Path.Combine("tree", "sub", "two.txt"), "two");
        ExpectDirectory(store, moved.Head, Path.Combine("second-copy", "sub"));
        ExpectFile(store, moved.Head, Path.Combine("other", "keep.txt"), "other");
    }

    private static void FrozenBuffers(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "base");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);

        byte[] literal = Utf8("frozen");
        byte[] splice = Utf8("X");
        var batch = store.BeginChanges("main", seed);
        batch.Write("frozen.txt", literal);
        batch.ReplaceRange("a.txt", 1, 1, splice);
        Array.Fill(literal, (byte)'!');
        Array.Fill(splice, (byte)'?');
        var published = batch.Commit();
        Check(published.Published, "a batch snapshots caller buffers while the operations are queued");
        ExpectFile(store, published.Head, "frozen.txt", "frozen");
        ExpectFile(store, published.Head, "a.txt", "bXse");

        var abandoned = store.BeginChanges("main", published.Head);
        abandoned.Write("abandoned.txt", Utf8("never"));
        abandoned.Dispose();
        Check(Capture(() => abandoned.Commit()) is ObjectDisposedException &&
            Capture(() => abandoned.Write("more.txt", Utf8("more"))) is ObjectDisposedException &&
            store.Head("main") == published.Head && store.Manifest(published.Head).GetEntry("abandoned.txt") == null,
            "a disposed batch neither accepts operations nor publishes");

        var once = store.BeginChanges("main", published.Head);
        once.Write("once.txt", Utf8("one"));
        var consumed = once.Commit();
        Check(consumed.Published && consumed.Head != published.Head &&
            Capture(() => once.Commit()) is ObjectDisposedException &&
            Capture(() => once.Write("twice.txt", Utf8("two"))) is ObjectDisposedException &&
            ReadText(store, consumed.Head, "once.txt") == "one" && store.Manifest(consumed.Head).GetEntry("twice.txt") == null,
            "a committed batch is consumed exactly once");

        int generations = GenerationDirectories(db).Length;
        var idle = store.BeginChanges("main", consumed.Head).Commit();
        Check(idle.Published && idle.Head == consumed.Head, "an empty batch reports the observed head as published");
        var noop = store.BeginChanges("main", consumed.Head);
        noop.CreateDirectory("ghost");
        noop.Delete("ghost");
        var restored = noop.Commit();
        Check(restored.Published && restored.Head == consumed.Head && store.Manifest(consumed.Head).GetEntry("ghost") == null,
            "a batch that restores its basis creates no generation");
        Check(GenerationDirectories(db).Length == generations && !HasStaging(db), "empty batches leave the layout unchanged");
    }

    private static void RejectedBatches(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "dir"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "dir", "child.txt"), "child");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var head = store.Initialize("main", source);
        int generations = GenerationDirectories(db).Length;

        void Reject<T>(string label, Action<ChangeSet> queue) where T : Exception
        {
            var batch = store.BeginChanges("main", head);
            batch.Write("prefix.txt", Utf8("prefix"));
            queue(batch);
            var first = Capture(() => batch.Commit());
            var again = Capture(() => batch.Commit());
            var manifest = store.Manifest(head);
            Check(first is T && again is ObjectDisposedException && store.Head("main") == head &&
                manifest.GetEntry("prefix.txt") == null && manifest.GetEntry("a.txt")?.Length == 5,
                "rejected " + label + " publishes nothing and consumes the batch");
        }

        Reject<DirectoryNotFoundException>("writing below a missing parent", b => b.Write(Path.Combine("missing", "file.txt"), Utf8("x")));
        Reject<IOException>("writing over a directory", b => b.Write("dir", Utf8("x")));
        Reject<IOException>("creating an existing directory", b => b.CreateDirectory("dir"));
        Reject<FileNotFoundException>("deleting an absent path", b => b.Delete("absent.txt"));
        Reject<FileNotFoundException>("splicing an absent file", b => b.ReplaceRange("absent.txt", 0, 0, Utf8("x")));
        Reject<IOException>("moving a directory inside itself", b => b.Move("dir", Path.Combine("dir", "sub")));
        Reject<IOException>("moving onto an existing path", b => b.Move("a.txt", "dir"));
        Reject<IOException>("copying onto an existing path", b => b.Copy("a.txt", "dir"));
        Reject<IOException>("deleting a non-empty directory without recursion", b => b.Delete("dir"));
        Reject<ArgumentException>("an unnormalized relative path", b => b.Write(Path.Combine("..", "escaped.txt"), Utf8("x")));
        Check(GenerationDirectories(db).Length == generations && !HasStaging(db),
            "rejected batches leave no staging or generation behind");

        var valid = store.BeginChanges("main", head);
        valid.Write("prefix.txt", Utf8("ok"));
        var published = valid.Commit();
        Check(published.Published && published.Head != head && ReadText(store, published.Head, "prefix.txt") == "ok",
            "a valid batch still publishes after every rejected batch");
    }

    private static void RacesAndCancellation(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);

        var winner = store.BeginChanges("main", seed);
        var loser = store.BeginChanges("main", seed);
        winner.Write("winner.txt", Utf8("first"));
        loser.Write("loser.txt", Utf8("second"));
        var won = winner.Commit();
        Check(won.Published && won.Head != seed && store.Head("main") == won.Head, "the first committer advances the branch");
        var lost = loser.Commit();
        var raced = store.Manifest(won.Head);
        Check(!lost.Published && lost.Head == won.Head && raced.GetEntry("winner.txt") != null &&
            raced.GetEntry("loser.txt") == null, "a stale expectation is reported without rebasing or touching the winner");

        var baseHead = won.Head;
        var left = Task.Run(() => Publish(store, baseHead, "left"));
        var right = Task.Run(() => Publish(store, baseHead, "right"));
        var results = Task.WhenAll(left, right).GetAwaiter().GetResult();
        var accepted = results.Where(r => r.Published).ToArray();
        var refused = results.Where(r => !r.Published).ToArray();
        Check(accepted.Length == 1 && refused.Length == 1 && refused[0].Head == accepted[0].Head,
            "concurrent batches from one head accept exactly one publish");
        var concurrent = store.Manifest(accepted[0].Head);
        Check((concurrent.GetEntry("left.txt") != null) != (concurrent.GetEntry("right.txt") != null),
            "the losing concurrent batch contributes nothing");

        string cancelSource = Directory.CreateDirectory(Path.Combine(root, "cancel-source")).FullName;
        File.WriteAllText(Path.Combine(cancelSource, "a.txt"), "alpha");
        string cancelDb = Path.Combine(root, "cancel-store");
        using var cancel = new CancellationTokenSource();
        bool armed = false;
        var guarded = SnapshotStore.Open(cancelDb, new StoreOptions
        {
            Policy = path =>
            {
                if (armed && path == "armed.txt") cancel.Cancel();
                return EntryPolicy.Track;
            }
        });
        var guardHead = guarded.Initialize("main", cancelSource);

        using var pre = new CancellationTokenSource();
        pre.Cancel();
        var stopped = guarded.BeginChanges("main", guardHead);
        stopped.Write("stopped.txt", Utf8("stopped"));
        var preError = Capture(() => stopped.Commit(pre.Token));
        Check(preError is OperationCanceledException canceled && canceled.CancellationToken == pre.Token &&
            guarded.Head("main") == guardHead && guarded.Manifest(guardHead).GetEntry("stopped.txt") == null &&
            Capture(() => stopped.Commit()) is ObjectDisposedException,
            "a pre-canceled token stops the commit and consumes the batch");

        armed = true;
        var interrupted = guarded.BeginChanges("main", guardHead);
        interrupted.Write("a.txt", Utf8("changed"));
        interrupted.Write("armed.txt", Utf8("cancel"));
        var midError = Capture(() => interrupted.Commit(cancel.Token));
        armed = false;
        var stable = guarded.Manifest(guardHead);
        Check(midError is OperationCanceledException stopped2 && stopped2.CancellationToken == cancel.Token &&
            guarded.Head("main") == guardHead && stable.GetEntry("armed.txt") == null && stable.GetEntry("a.txt")?.Length == 5 &&
            !HasStaging(cancelDb) && GenerationDirectories(cancelDb).Length == 1,
            "cancellation during the commit leaves the head and staging clean");
        var sanity = guarded.BeginChanges("main", guardHead);
        sanity.Write("sanity.txt", Utf8("sanity"));
        var sane = sanity.Commit();
        Check(sane.Published && guarded.Head("main") == sane.Head && ReadText(guarded, sane.Head, "sanity.txt") == "sanity",
            "the store commits normally after cancellation");
    }

    private static void PoliciesAndQuotas(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "tree"));
        Directory.CreateDirectory(Path.Combine(source, "snap"));
        Directory.CreateDirectory(Path.Combine(source, "secret"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "tree", "child.txt"), "child");
        File.WriteAllText(Path.Combine(source, "snap", "note.txt"), "note");
        File.WriteAllText(Path.Combine(source, "secret", "token.txt"), "token");
        static EntryPolicy Policy(string path) =>
            path == "secret" ? EntryPolicy.Exclude : path == "snap" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track;
        string db = Path.Combine(root, "store");
        var options = new StoreOptions { Policy = Policy };
        var store = SnapshotStore.Open(db, options);
        var seed = store.Initialize("main", source);
        var basis = store.Manifest(seed);
        Check(basis.GetEntry(Path.Combine("secret", "token.txt")) == null && basis.GetEntry("secret") == null &&
            basis.GetEntry(Path.Combine("snap", "note.txt"))?.SnapshotOnly == true && basis.FileCount == 3,
            "the seed prunes excluded trees and marks snapshot-only descendants");

        void Denied(string label, Action<ChangeSet> queue)
        {
            var batch = store.BeginChanges("main", seed);
            queue(batch);
            Check(Capture(() => batch.Commit()) is IOException && store.Head("main") == seed &&
                store.Manifest(seed).FileCount == 3, "the path policy rejects " + label);
        }

        Denied("a write below an excluded directory", b => b.Write(Path.Combine("secret", "new.txt"), Utf8("x")));
        Denied("a write over a snapshot-only file", b => b.Write(Path.Combine("snap", "note.txt"), Utf8("x")));
        Denied("a directory below a snapshot-only root", b => b.CreateDirectory(Path.Combine("snap", "inner")));
        Denied("a move into a snapshot-only name", b => b.Move("tree", "snap"));
        Denied("a move of a snapshot-only directory", b => b.Move("snap", "moved"));
        Denied("a copy into an excluded subtree", b => b.Copy("tree", Path.Combine("secret", "tree")));

        var allowed = store.BeginChanges("main", seed);
        allowed.Write("allowed.txt", Utf8("ok"));
        var allowedResult = allowed.Commit();
        Check(allowedResult.Published && ReadText(store, allowedResult.Head, "allowed.txt") == "ok",
            "ordinary tracked paths remain writable under a policy");

        var drifted = SnapshotStore.Open(db, options with { PolicyVersion = "2" });
        var driftedBatch = drifted.BeginChanges("main", allowedResult.Head);
        driftedBatch.Write("drifted.txt", Utf8("x"));
        Check(Capture(() => driftedBatch.Commit()) is InvalidOperationException && drifted.Head("main") == allowedResult.Head,
            "a changed policy version refuses to reuse the stored basis");

        string quotaSource = Directory.CreateDirectory(Path.Combine(root, "quota-source")).FullName;
        File.WriteAllText(Path.Combine(quotaSource, "a.txt"), "aaaa");
        string quotaDb = Path.Combine(root, "quota-store");
        var limited = SnapshotStore.Open(quotaDb, new StoreOptions { MaxFiles = 2, MaxLogicalBytes = 12 });
        var limitedSeed = limited.Initialize("main", quotaSource);
        var seedView = limited.Manifest(limitedSeed);
        Check(seedView.FileCount == 1 && seedView.LogicalBytes == 4, "the quota seed fits both limits");
        var fit = limited.BeginChanges("main", limitedSeed);
        fit.Write("b.txt", Utf8("bbbbbbbb"));
        var fitted = fit.Commit();
        var fittedView = limited.Manifest(fitted.Head);
        Check(fitted.Published && fittedView.FileCount == 2 && fittedView.LogicalBytes == 12,
            "a batch exactly at both limits publishes");

        void OverBudget(string label, Action<ChangeSet> queue)
        {
            var batch = limited.BeginChanges("main", fitted.Head);
            queue(batch);
            Check(Capture(() => batch.Commit()) is NotSupportedException && limited.Head("main") == fitted.Head &&
                limited.Manifest(fitted.Head).FileCount == 2, "the quota rejects " + label);
        }

        OverBudget("a third file", b => b.Write("c.txt", Utf8("x")));
        OverBudget("an overwrite beyond the byte limit", b => b.Write("a.txt", Utf8("123456789")));

        var spare = limited.BeginChanges("main", fitted.Head);
        spare.CreateDirectory("empty");
        var withDirectory = spare.Commit();
        var directoryView = limited.Manifest(withDirectory.Head);
        Check(withDirectory.Published && directoryView.GetEntry("empty") is { Kind: EntryKind.Directory } &&
            directoryView.FileCount == 2 && directoryView.LogicalBytes == 12, "an empty directory does not consume the file quota");
        var swap = limited.BeginChanges("main", withDirectory.Head);
        swap.Delete("b.txt");
        swap.Write("c.txt", Utf8("x"));
        var swapped = swap.Commit();
        var swappedView = limited.Manifest(swapped.Head);
        Check(swapped.Published && swappedView.GetEntry("b.txt") == null && swappedView.GetEntry("c.txt") != null &&
            swappedView.FileCount == 2 && swappedView.LogicalBytes == 5, "a batch frees quota within its own ordered view");
    }

    private static void GarbageCollection(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        var first = store.BeginChanges("main", seed);
        first.Write("a.txt", Utf8("alpha2"));
        var tip1 = first.Commit();
        Check(tip1.Published && tip1.Head != seed, "the first change set publishes its generation");
        store.Pin(seed);
        var second = store.BeginChanges("main", tip1.Head);
        second.Write("b.txt", Utf8("beta2"));
        var tip2 = second.Commit();
        Check(tip2.Published && store.Head("main") == tip2.Head, "the second change set extends the delta chain");

        store.CollectGarbage(new GcOptions { KeepLast = 1, KeepClosedWorkspaces = false });
        Check(!store.GetRevision(seed).DataReclaimed && store.GetRevision(tip1.Head).DataReclaimed,
            "collection keeps the pinned basis while an unpinned delta expires");
        store.CreateBranch("old", seed);
        var fromOld = store.BeginChanges("old", seed);
        fromOld.Copy("a.txt", "a-copy.txt");
        var oldTip = fromOld.Commit();
        Check(oldTip.Published && oldTip.Head != seed && ReadText(store, oldTip.Head, "a-copy.txt") == "alpha",
            "a pinned basis still serves change sets and their copies after collection");

        store.Unpin(seed);
        Check(store.DeleteBranch("old", oldTip.Head), "the temporary branch is retired");
        store.CollectGarbage(new GcOptions { KeepLast = 1 });
        Check(store.GetRevision(seed).DataReclaimed && !store.GetRevision(tip2.Head).DataReclaimed,
            "an unreferenced basis loses its payloads while the live head stays intact");
        Check(store.Manifest(seed).GetEntry("a.txt")?.Length == 5, "reclaimed metadata remains readable");
        var read = Capture(() => store.OpenRead(seed, "a.txt"));
        Check(read is InvalidOperationException, "payload reads fail closed after reclamation");

        var pending = store.BeginChanges("main", tip2.Head);
        pending.Write("pending.txt", Utf8("pending"));
        store.CollectGarbage(new GcOptions { KeepClosedWorkspaces = false });
        var committed = pending.Commit();
        Check(committed.Published && ReadText(store, committed.Head, "pending.txt") == "pending",
            "a queued batch commits after collection retains the head it was built against");
        var stale = store.BeginChanges("main", seed);
        stale.Write("stale.txt", Utf8("stale"));
        var staleResult = stale.Commit();
        Check(!staleResult.Published && staleResult.Head == committed.Head &&
            store.Manifest(committed.Head).GetEntry("stale.txt") == null,
            "a stale expectation against reclaimed history reports the head without reading it");
    }

    private static void DamagedSources(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(source, "b.txt"), "world");
        string db = Path.Combine(root, "store");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);
        string payload = Path.Combine(db, "generations", seed.Value, "files", "a.txt");
        Check(File.Exists(payload), "the seed payload is stored under its owning generation");
        int generations = GenerationDirectories(db).Length;

        void Tamper(string text)
        {
            File.SetAttributes(payload, FileAttributes.Normal);
            File.WriteAllText(payload, text);
            File.SetAttributes(payload, FileAttributes.ReadOnly);
        }

        void ExpectDamaged(string label, Action<ChangeSet> queue)
        {
            var batch = store.BeginChanges("main", seed);
            queue(batch);
            var error = Capture(() => batch.Commit());
            Check(error is InvalidDataException && store.Head("main") == seed &&
                store.Manifest(seed).GetEntry("a.txt")?.Length == 5 &&
                GenerationDirectories(db).Length == generations && !HasStaging(db) &&
                Capture(() => batch.Commit()) is ObjectDisposedException,
                "a damaged owner rejects " + label + " without publishing or staging");
        }

        Tamper("HELL0");
        ExpectDamaged("a copy", b => b.Copy("a.txt", "copy.txt"));
        ExpectDamaged("a move", b => b.Move("a.txt", "moved.txt"));
        ExpectDamaged("a splice", b => b.ReplaceRange("a.txt", 1, 1, Utf8("X")));
        Tamper("hello");
        var repaired = store.BeginChanges("main", seed);
        repaired.Copy("a.txt", "copy.txt");
        var published = repaired.Commit();
        Check(published.Published && published.Head != seed && ReadText(store, published.Head, "copy.txt") == "hello",
            "restoring the owner makes the same copy publish");
    }

    private static PublishResult Publish(SnapshotStore store, GenerationId expected, string name)
    {
        var batch = store.BeginChanges("main", expected);
        batch.Write(name + ".txt", Utf8(name));
        return batch.Commit();
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("ChangeSetChecks: " + label);
        Console.WriteLine("PASS change set: " + label);
    }

    private static Exception? Capture(Action action)
    {
        try { action(); return null; }
        catch (Exception error) { return error; }
    }

    private static string ReadText(SnapshotStore store, GenerationId id, string path)
    {
        using var reader = new StreamReader(store.OpenRead(id, path));
        return reader.ReadToEnd();
    }

    private static void ExpectFile(SnapshotStore store, GenerationId id, string path, string text)
    {
        var entry = store.Manifest(id).GetEntry(path);
        Check(entry is { Kind: EntryKind.File } && entry.Length == Encoding.UTF8.GetByteCount(text) &&
            ReadText(store, id, path) == text, "the generation stores " + path + " with the expected bytes");
    }

    private static void ExpectDirectory(SnapshotStore store, GenerationId id, string path) =>
        Check(store.Manifest(id).GetEntry(path) is { Kind: EntryKind.Directory }, "the generation stores directory " + path);

    private static void ExpectGone(SnapshotStore store, GenerationId id, string path) =>
        Check(store.Manifest(id).GetEntry(path) is null, "the generation omits " + path);

    private static string[] GenerationDirectories(string db) => Directory.GetDirectories(Path.Combine(db, "generations"));

    private static bool HasStaging(string db) =>
        GenerationDirectories(db).Any(d => Path.GetFileName(d).EndsWith(".building", StringComparison.Ordinal));
}
