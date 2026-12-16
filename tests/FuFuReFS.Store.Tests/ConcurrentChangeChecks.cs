using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Path-guarded batches and branch merges: ChangeSet.RequireUnchanged and ChangeSet.CommitIfUnchanged protect
/// every source, target, parent and subtree path of the queued operations plus explicit read paths, while the
/// default Commit stays a full-head compare-and-swap. SnapshotStore.MergeBranches merges source (theirs) into
/// destination (ours) with fast-forward, reverse keeping, divergence, conflicts and stale heads.
/// The caller owns and deletes <c>root</c>, which must not exist yet.
/// </summary>
internal static class ConcurrentChangeChecks
{
    public static void Run(string root)
    {
        string basis = Directory.CreateDirectory(root).FullName;
        PathGuardedChanges(Path.Combine(basis, "changes"));
        BranchMerges(Path.Combine(basis, "merge"));
    }

    private static void PathGuardedChanges(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "dir", "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
        File.WriteAllText(Path.Combine(source, "dir", "one.txt"), "one");
        File.WriteAllText(Path.Combine(source, "dir", "two.txt"), "two");
        File.WriteAllText(Path.Combine(source, "dir", "sub", "leaf.txt"), "leaf");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);

        string Lane(string name)
        {
            store.CreateBranch(name, seed);
            return name;
        }

        // Unrelated edits of two siblings in one directory both publish; the second batch rebases onto the first.
        string siblings = Lane("siblings");
        var leftSibling = store.BeginChanges(siblings, seed);
        leftSibling.Write(Path.Combine("dir", "one.txt"), Utf8("ONE"));
        var rightSibling = store.BeginChanges(siblings, seed);
        rightSibling.Write(Path.Combine("dir", "two.txt"), Utf8("TWO"));
        var firstSibling = leftSibling.CommitIfUnchanged();
        var secondSibling = rightSibling.CommitIfUnchanged();
        Check(firstSibling.Published && secondSibling.Published && firstSibling.Head != seed &&
            secondSibling.Head != firstSibling.Head && store.Head(siblings) == secondSibling.Head,
            "unrelated edits of siblings under one parent both publish");
        ExpectFile(store, secondSibling.Head, Path.Combine("dir", "one.txt"), "ONE");
        ExpectFile(store, secondSibling.Head, Path.Combine("dir", "two.txt"), "TWO");
        ExpectFile(store, secondSibling.Head, Path.Combine("dir", "sub", "leaf.txt"), "leaf");
        ExpectFile(store, secondSibling.Head, "a.txt", "alpha");

        // Concurrent edits of the same target path reject the later batch without writing anything.
        string same = Lane("same");
        var sameLeft = store.BeginChanges(same, seed);
        sameLeft.Write("a.txt", Utf8("ALPHA"));
        var sameRight = store.BeginChanges(same, seed);
        sameRight.Write("a.txt", Utf8("BRAVO"));
        var sameWinner = sameLeft.CommitIfUnchanged();
        var sameLoser = sameRight.CommitIfUnchanged();
        Check(sameWinner.Published && !sameLoser.Published && sameLoser.Head == sameWinner.Head &&
            store.Head(same) == sameWinner.Head, "a concurrent edit of the same path is rejected by path guards");
        ExpectFile(store, sameWinner.Head, "a.txt", "ALPHA");
        Check(Capture(() => sameRight.CommitIfUnchanged()) is ObjectDisposedException,
            "a rejected path-guarded batch is consumed");

        // A concurrent change to the source of a queued delete rejects it.
        string sources = Lane("sources");
        var remover = store.BeginChanges(sources, seed);
        remover.Delete("b.txt");
        var bEditor = store.BeginChanges(sources, seed);
        bEditor.Write("b.txt", Utf8("BETA"));
        var bEdited = bEditor.CommitIfUnchanged();
        var removed = remover.CommitIfUnchanged();
        Check(bEdited.Published && !removed.Published && removed.Head == bEdited.Head && store.Head(sources) == bEdited.Head,
            "a changed source path rejects a guarded delete");
        ExpectFile(store, bEdited.Head, "b.txt", "BETA");

        // Removing the immediate parent while a write is queued rejects the write instead of throwing.
        string parent = Lane("parent");
        var childWriter = store.BeginChanges(parent, seed);
        childWriter.Write(Path.Combine("dir", "sub", "new.txt"), Utf8("new"));
        var pruner = store.BeginChanges(parent, seed);
        pruner.Delete(Path.Combine("dir", "sub"), recursive: true);
        var pruned = pruner.CommitIfUnchanged();
        var orphan = childWriter.CommitIfUnchanged();
        var prunedView = store.Manifest(pruned.Head);
        Check(pruned.Published && !orphan.Published && orphan.Head == pruned.Head && store.Head(parent) == pruned.Head,
            "a deleted parent rejects a guarded write");
        Check(prunedView.GetEntry(Path.Combine("dir", "sub")) == null &&
            prunedView.GetEntry(Path.Combine("dir", "sub", "new.txt")) == null &&
            prunedView.GetEntry("dir") is { Kind: EntryKind.Directory }, "the write did not recreate the missing parent");

        // A concurrent edit inside a directory rejects a queued subtree move of that directory.
        string subtree = Lane("subtree");
        var mover = store.BeginChanges(subtree, seed);
        mover.Move("dir", "relocated");
        var agitator = store.BeginChanges(subtree, seed);
        agitator.Write(Path.Combine("dir", "one.txt"), Utf8("ONE"));
        var agitated = agitator.CommitIfUnchanged();
        var moved = mover.CommitIfUnchanged();
        Check(agitated.Published && !moved.Published && moved.Head == agitated.Head && store.Head(subtree) == agitated.Head,
            "a touched descendant rejects a guarded subtree move");
        ExpectFile(store, agitated.Head, Path.Combine("dir", "one.txt"), "ONE");
        Check(store.Manifest(agitated.Head).GetEntry("relocated") == null, "the subtree stayed in place");

        // A concurrent creation at the destination rejects a queued move.
        string target = Lane("target");
        var planter = store.BeginChanges(target, seed);
        planter.Move("a.txt", "renamed.txt");
        var squatter = store.BeginChanges(target, seed);
        squatter.Write("renamed.txt", Utf8("SQUAT"));
        var squatted = squatter.CommitIfUnchanged();
        var displaced = planter.CommitIfUnchanged();
        Check(squatted.Published && !displaced.Published && displaced.Head == squatted.Head && store.Head(target) == squatted.Head,
            "a concurrent destination rejects a guarded move");
        ExpectFile(store, squatted.Head, "a.txt", "alpha");
        ExpectFile(store, squatted.Head, "renamed.txt", "SQUAT");

        // RequireUnchanged protects an extra read path even when the written paths are disjoint.
        string reads = Lane("reads");
        var reader = store.BeginChanges(reads, seed);
        reader.RequireUnchanged("b.txt");
        reader.Write("a.txt", Utf8("READER"));
        var bWriter = store.BeginChanges(reads, seed);
        bWriter.Write("b.txt", Utf8("BETA"));
        var bWritten = bWriter.CommitIfUnchanged();
        var staleRead = reader.CommitIfUnchanged();
        Check(bWritten.Published && !staleRead.Published && staleRead.Head == bWritten.Head && store.Head(reads) == bWritten.Head,
            "a changed extra read path rejects the batch");
        ExpectFile(store, staleRead.Head, "a.txt", "alpha");
        ExpectFile(store, staleRead.Head, "b.txt", "BETA");

        // An unchanged read path still allows a rebase onto an unrelated commit.
        string kept = Lane("kept");
        var checker = store.BeginChanges(kept, seed);
        checker.RequireUnchanged("b.txt");
        checker.Write("a.txt", Utf8("CHECKED"));
        var otherWriter = store.BeginChanges(kept, seed);
        otherWriter.Write(Path.Combine("dir", "two.txt"), Utf8("TWO"));
        var otherWritten = otherWriter.CommitIfUnchanged();
        var checkedResult = checker.CommitIfUnchanged();
        Check(otherWritten.Published && checkedResult.Published && checkedResult.Head != otherWritten.Head &&
            store.Head(kept) == checkedResult.Head, "an unchanged read path still rebases onto an unrelated commit");
        ExpectFile(store, checkedResult.Head, "a.txt", "CHECKED");
        ExpectFile(store, checkedResult.Head, "b.txt", "beta");
        ExpectFile(store, checkedResult.Head, Path.Combine("dir", "two.txt"), "TWO");

        // The default Commit ignores path guards and keeps full-head compare-and-swap.
        string cas = Lane("cas");
        var casFirst = store.BeginChanges(cas, seed);
        casFirst.Write(Path.Combine("dir", "one.txt"), Utf8("ONE"));
        var casWinner = casFirst.Commit();
        var casSecond = store.BeginChanges(cas, seed);
        casSecond.RequireUnchanged("a.txt");
        casSecond.Write(Path.Combine("dir", "two.txt"), Utf8("TWO"));
        var casLoser = casSecond.Commit();
        Check(casWinner.Published && !casLoser.Published && casLoser.Head == casWinner.Head && store.Head(cas) == casWinner.Head,
            "the default commit keeps full-head compare-and-swap");
        ExpectFile(store, casWinner.Head, Path.Combine("dir", "two.txt"), "two");
    }

    private static void BranchMerges(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
        File.WriteAllText(Path.Combine(source, "keep.txt"), "keep");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);

        // Fast-forward: the destination is an ancestor of the source and adopts the source head directly.
        store.CreateBranch("ff-src", seed);
        store.CreateBranch("ff-dest", seed);
        var ffFirst = store.BeginChanges("ff-src", seed);
        ffFirst.Write("a.txt", Utf8("forward"));
        var ffStep = ffFirst.Commit();
        var ffSecond = store.BeginChanges("ff-src", ffStep.Head);
        ffSecond.Write("b.txt", Utf8("forward-b"));
        var ffSource = ffSecond.Commit();
        var staleSourceReview = store.MergeBranches("ff-src", "ff-dest", seed, expectedSource: ffStep.Head);
        Check(!staleSourceReview.Published && store.Head("ff-dest") == seed, "a newer unreviewed source cannot be published");
        var fastForward = store.MergeBranches("ff-src", "ff-dest", seed, expectedSource: ffSource.Head);
        Check(fastForward.Published && fastForward.Head == ffSource.Head && store.Head("ff-dest") == ffSource.Head &&
            store.Head("ff-src") == ffSource.Head, "a merge fast-forwards the destination to the source head");
        ExpectFile(store, fastForward.Head, "a.txt", "forward");
        ExpectFile(store, fastForward.Head, "b.txt", "forward-b");
        ExpectFile(store, fastForward.Head, "keep.txt", "keep");

        // Reverse: the source is behind the destination, so the destination keeps its tree.
        store.CreateBranch("rev-src", seed);
        store.CreateBranch("rev-dest", seed);
        var revBatch = store.BeginChanges("rev-dest", seed);
        revBatch.Write("b.txt", Utf8("KEPT"));
        var revDest = revBatch.Commit();
        var reverse = store.MergeBranches("rev-src", "rev-dest", revDest.Head);
        Check(reverse.Published && store.Head("rev-dest") == reverse.Head && store.Head("rev-src") == seed,
            "merging an ancestor source publishes and keeps the destination tree");
        ExpectFile(store, reverse.Head, "a.txt", "alpha");
        ExpectFile(store, reverse.Head, "b.txt", "KEPT");
        ExpectFile(store, reverse.Head, "keep.txt", "keep");

        // Diverged without conflicts: ours is the destination, theirs is the source, and both edits land.
        store.CreateBranch("div-src", seed);
        store.CreateBranch("div-dest", seed);
        var divSourceBatch = store.BeginChanges("div-src", seed);
        divSourceBatch.Write("a.txt", Utf8("source-a"));
        var divSource = divSourceBatch.Commit();
        var divDestBatch = store.BeginChanges("div-dest", seed);
        divDestBatch.Write("b.txt", Utf8("dest-b"));
        var divDest = divDestBatch.Commit();
        var diverged = store.MergeBranches("div-src", "div-dest", divDest.Head);
        Check(diverged.Published && diverged.Head != divDest.Head && diverged.Head != divSource.Head &&
            store.Head("div-dest") == diverged.Head && store.Head("div-src") == divSource.Head,
            "a divergent merge publishes one new destination head and leaves the source");
        ExpectFile(store, diverged.Head, "a.txt", "source-a");
        ExpectFile(store, diverged.Head, "b.txt", "dest-b");
        ExpectFile(store, diverged.Head, "keep.txt", "keep");

        // Conflicts publish nothing; a rule can resolve them with theirs taken from the source branch.
        store.CreateBranch("con-src", seed);
        store.CreateBranch("con-dest", seed);
        var conSourceBatch = store.BeginChanges("con-src", seed);
        conSourceBatch.Write("a.txt", Utf8("SOURCE"));
        conSourceBatch.Write("s.txt", Utf8("only-source"));
        var conSource = conSourceBatch.Commit();
        var conDestBatch = store.BeginChanges("con-dest", seed);
        conDestBatch.Write("a.txt", Utf8("DEST"));
        var conDest = conDestBatch.Commit();
        var conflict = store.MergeBranches("con-src", "con-dest", conDest.Head);
        var conflictView = store.Manifest(store.Head("con-dest"));
        Check(!conflict.Published && conflict.Head == conDest.Head && store.Head("con-dest") == conDest.Head,
            "a conflicting merge publishes nothing and reports the destination head");
        Check(conflict.Plan?.HasConflicts == true, "the conflicting merge returns the conflicted plan");
        ExpectFile(store, store.Head("con-dest"), "a.txt", "DEST");
        Check(conflictView.GetEntry("s.txt") == null, "the conflicted merge did not add the source-only file");
        ExpectFile(store, store.Head("con-src"), "a.txt", "SOURCE");
        Check(store.Head("con-src") == conSource.Head, "the source branch is unchanged by a conflicting merge");

        store.CreateBranch("race-src", conSource.Head);
        var racingRules = new MergeRules().Add("a.txt", MergeStrategy.ContentMerge);
        bool callback = false;
        racingRules.ContentMerger = streams =>
        {
            callback = true;
            using var update = store.BeginChanges("race-src", conSource.Head);
            update.Write("new.txt", "moved"u8);
            if (!update.Commit().Published) throw new InvalidOperationException("unexpected interleaving");
            streams.Theirs.CopyTo(streams.Output);
            return MergeOutput.Written;
        };
        var raced = store.MergeBranches("race-src", "con-dest", conDest.Head, racingRules);
        Check(callback && !raced.Published && store.Head("con-dest") == conDest.Head,
            "source moved in a content callback: neither deadlock nor stale candidate published");
        var rules = new MergeRules().Add("a.txt", MergeStrategy.Theirs);
        var resolved = store.MergeBranches("con-src", "con-dest", conDest.Head, rules);
        Check(resolved.Published && resolved.Head != conDest.Head && resolved.Head != conSource.Head &&
            store.Head("con-dest") == resolved.Head, "a rule resolves the conflict with theirs taken from the source");
        ExpectFile(store, resolved.Head, "a.txt", "SOURCE");
        ExpectFile(store, resolved.Head, "s.txt", "only-source");
        ExpectFile(store, resolved.Head, "keep.txt", "keep");
        Check(store.Head("con-src") == conSource.Head, "the resolved merge leaves the source branch untouched");

        // An old destination expectation fails before any planning.
        store.CreateBranch("stale-src", seed);
        store.CreateBranch("stale-dest", seed);
        var staleDestBatch = store.BeginChanges("stale-dest", seed);
        staleDestBatch.Write("a.txt", Utf8("dest-advanced"));
        var staleDest = staleDestBatch.Commit();
        var staleSourceBatch = store.BeginChanges("stale-src", seed);
        staleSourceBatch.Write("b.txt", Utf8("source-b"));
        var staleSource = staleSourceBatch.Commit();
        var stale = store.MergeBranches("stale-src", "stale-dest", seed);
        Check(!stale.Published && stale.Head == staleDest.Head && store.Head("stale-dest") == staleDest.Head,
            "an old destination expectation fails before planning");
        ExpectFile(store, staleDest.Head, "a.txt", "dest-advanced");
        ExpectFile(store, staleDest.Head, "b.txt", "beta");
        Check(store.Head("stale-src") == staleSource.Head, "a stale merge leaves the source branch untouched");
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("ConcurrentChangeChecks: " + label);
        Console.WriteLine("PASS concurrent change: " + label);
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
}
