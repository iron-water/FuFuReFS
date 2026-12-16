using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

internal static class FileHistoryChecks
{
    public static void Run(string root)
    {
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
        string P(string name) => Path.Combine(root, name);
        string Text(Stream stream)
        {
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        // ---------------------------------------------------------------- fixture on one linear branch
        Directory.CreateDirectory(P("source"));
        File.WriteAllText(P("source/app.txt"), "one\ntwo\nthree\n");
        File.WriteAllText(P("source/notes.txt"), "n1\nn2\n");
        File.WriteAllText(P("source/carried.txt"), "carried\n");
        Directory.CreateDirectory(P("source/dir"));
        File.WriteAllText(P("source/dir/nested.txt"), "nested\n");
        var store = SnapshotStore.Open(P("store"), new() { CompactEvery = 2 });
        var s0 = store.Initialize("main", P("source"));
        GenerationId g1, g2, g3, g4;
        using (var work = store.Fork("main", P("work")))
        {
            File.WriteAllText(P("work/app.txt"), "one\nTWO\nthree\n");
            g1 = work.Checkpoint().Id;
            Check(store.Publish(work, "main", s0).Published, "publish content edit");

            File.WriteAllText(P("work/app.txt"), "one\nTWO\nthree\nfour\n");
            g2 = work.Checkpoint().Id;
            Check(store.Publish(work, "main", g1).Published, "publish appended line");

            File.WriteAllText(P("work/notes.txt"), "n1\nn2\n");
            File.SetLastWriteTimeUtc(P("work/notes.txt"), new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            g3 = work.Checkpoint().Id;
            Check(store.Publish(work, "main", g2).Published, "publish metadata-only edit");

            File.Delete(P("work/notes.txt"));
            g4 = work.Checkpoint().Id;
            Check(store.Publish(work, "main", g3).Published, "publish deletion");
        }
        Check(store.Head("main") == g4 && store.GetRevision(g2).Depth == 0 && store.GetRevision(g1).Depth == 1,
            "compaction shapes the storage chain while logical history stays linear");

        // ---------------------------------------------------------------- file history
        var all = store.GetFileHistory("main", "app.txt", new() { IncludeUnchanged = true });
        Check(all.Versions.Select(v => v.Generation).SequenceEqual([g4, g3, g2, g1, s0]), "history lists every generation newest first");
        Check(all.Stop == HistoryStop.Root && all.Resume is null && all.Inspected == 5, "history reaches an uncut root");
        Check(all.Versions.Select(v => v.Change).SequenceEqual([
            FileChangeKind.Unchanged, FileChangeKind.Unchanged, FileChangeKind.Modified, FileChangeKind.Modified, FileChangeKind.Created]),
            "change kinds follow the older lineage state");
        Check(all.Versions.All(v => v.Entry is not null && v.Entry == store.Manifest(v.Generation).GetEntry("app.txt")),
            "history entries equal the verified replay of their generation");
        Check(all.Versions[0].Owner == g2 && all.Versions[0].PayloadPath == "app.txt" && all.Versions.All(v => v.ContentReadable) &&
            all.Versions.All(v => !v.IsMerge && v.MergeParent is null && !v.HistoryTruncated && !v.Boundary),
            "unchanged generations inherit the payload owner of the generation that produced the content");
        var changes = store.GetFileHistory("main", "app.txt");
        Check(changes.Versions.Select(v => v.Generation).SequenceEqual([g2, g1, s0]) && changes.Stop == HistoryStop.Root,
            "the default filter returns only generations that changed the path");

        var paged = new List<FileVersion>();
        GenerationId? resume = null;
        int pages = 0;
        do
        {
            var page = store.GetFileHistory("main", "app.txt", new() { IncludeUnchanged = true, Limit = 2, ContinueFrom = resume });
            paged.AddRange(page.Versions);
            resume = page.Resume;
            pages++;
            Check(resume is null ? page.Stop == HistoryStop.Root : page.Stop == HistoryStop.Limit && page.Versions.Count == 2,
                "page " + pages + " reports its bound honestly");
        } while (resume is not null && pages < 10);
        Check(paged.Select(v => v.Generation).SequenceEqual([g4, g3, g2, g1, s0]) && pages == 3, "pages concatenate without gaps or repeats");
        var bounded = store.GetFileHistory("main", "app.txt", new() { IncludeUnchanged = true, MaxGenerations = 2 });
        Check(bounded.Inspected == 2 && bounded.Stop == HistoryStop.Limit && bounded.Resume == g2 && bounded.Versions.Count == 2,
            "the ancestry bound stops with a resume point");
        var tail = store.GetFileHistory("main", "app.txt", new() { IncludeUnchanged = true, ContinueFrom = bounded.Resume });
        Check(tail.Versions.Select(v => v.Generation).SequenceEqual([g2, g1, s0]) && tail.Stop == HistoryStop.Root,
            "continuation resumes exactly at the bound");
        Check(store.GetFileHistory("main", "missing.txt") is { Versions.Count: 0, Stop: HistoryStop.Root, Inspected: 5 },
            "an absent path has no versions");
        var notes = store.GetFileHistory("main", "notes.txt");
        Check(notes.Versions.Select(v => (v.Generation, v.Change)).SequenceEqual([(g4, FileChangeKind.Deleted), (g3, FileChangeKind.Modified), (s0, FileChangeKind.Created)]),
            "deletions and metadata-only edits are both recorded");
        Check(notes.Versions[0].Entry is null && notes.Versions[0].Owner is null && !notes.Versions[0].ContentReadable,
            "a deleted version has no entry or payload");

        // ---------------------------------------------------------------- content backtracking
        var contents = store.GetFileContents("main", "app.txt", new() { Limit = 0 });
        Check(contents.Versions.Select(v => v.Generation).SequenceEqual([g2, g1, s0]) && contents.Stop == HistoryStop.Root,
            "content versions collapse unchanged generations");
        Check(contents.Versions.Select(v => v.Change).SequenceEqual([FileChangeKind.Modified, FileChangeKind.Modified, FileChangeKind.Created]),
            "content versions ignore metadata-only generations");
        Check(contents.Versions.All(v => v.Readable && store.CanReadVersion(v.Generation, "app.txt")), "every retained content version opens");
        Check(Text(store.OpenFileVersion(s0, "app.txt")) == "one\ntwo\nthree\n" && Text(store.OpenFileVersion(g1, "app.txt")) == "one\nTWO\nthree\n" &&
            Text(store.OpenFileVersion(g2, "app.txt")) == "one\nTWO\nthree\nfour\n", "content generations read back their own bytes");
        var noteContents = store.GetFileContents("main", "notes.txt", new() { Limit = 0 });
        Check(noteContents.Versions.Count == 1 && noteContents.Versions[0].Generation == s0 && noteContents.Versions[0].Change == FileChangeKind.Created,
            "a metadata-only rewrite is not a new content version");
        GenerationId? contentResume = null;
        var collectedContents = new List<FileContentVersion>();
        do
        {
            var page = store.GetFileContents("main", "app.txt", new() { Limit = 1, ContinueFrom = contentResume });
            collectedContents.AddRange(page.Versions);
            contentResume = page.Resume;
        } while (contentResume is not null && collectedContents.Count < 10);
        Check(collectedContents.Select(v => v.Generation).SequenceEqual([g2, g1, s0]) && contentResume is null,
            "content versions page by continuation");

        // ---------------------------------------------------------------- blame
        var blame = store.GetFileBlame("main", "app.txt");
        Check(blame.Status == BlameStatus.Ok && blame.Complete && blame.Stop == HistoryStop.Root && blame.TotalLines == 4 && blame.Note is null,
            "blame proves every line back to the root");
        Check(blame.Lines.Select(l => l.Text).SequenceEqual(["one", "TWO", "three", "four"]) && blame.Lines.Select(l => l.Line).SequenceEqual([1, 2, 3, 4]),
            "blame rows follow the file");
        Check(blame.Lines.Select(l => l.Generation).SequenceEqual([s0, g1, s0, g2]), "each line is attributed to the generation that introduced it");
        Check(blame.Lines.All(l => l.Origin == BlameOrigin.Proven && l.MergeParent is null && l.Verified), "proven lines need no boundary flag");
        var slice = store.GetFileBlame("main", "app.txt", new() { StartLine = 2, LineCount = 2 });
        Check(slice.Lines.Select(l => l.Line).SequenceEqual([2, 3]) && slice.Lines[0].Text == "TWO" && slice.Lines[0].Generation == g1 &&
            slice.TotalLines == 4 && slice.Complete, "a line range limits rows, not attribution");
        var oldBlame = store.GetFileBlame(g1, "app.txt");
        Check(oldBlame.Lines.Select(l => l.Text).SequenceEqual(["one", "TWO", "three"]) && oldBlame.Lines[1].Generation == g1 &&
            oldBlame.Lines[0].Generation == s0 && oldBlame.Complete, "an older stored version blames its own content");
        Check(store.GetFileBlame("main", "notes.txt") is { Status: BlameStatus.Absent, Lines.Count: 0 }, "blame reports an absent path");
        Check(store.GetFileBlame("main", "dir").Status == BlameStatus.NotRegularFile, "blame refuses a directory");
        Check(store.GetFileBlame("main", "app.txt", new() { MaxBytes = 3 }).Status == BlameStatus.TooLarge, "blame reports the payload bound");

        // ---------------------------------------------------------------- generation list and logical diff
        var generations = store.ListGenerations("main", new() { Limit = 0 });
        Check(generations.Generations.Select(r => r.Id).SequenceEqual([g4, g3, g2, g1, s0]) && generations.Stop == HistoryStop.Root,
            "generation list follows the first parent chain");
        var firstTwo = store.ListGenerations("main", new() { Limit = 2 });
        Check(firstTwo.Generations.Count == 2 && firstTwo.Stop == HistoryStop.Limit && firstTwo.Resume == g2, "generation list pages by continuation");
        var rest = store.ListGenerations("main", new() { Limit = 0, ContinueFrom = firstTwo.Resume });
        Check(rest.Generations.Select(r => r.Id).SequenceEqual([g2, g1, s0]) && rest.Stop == HistoryStop.Root, "generation continuation starts at the resume point");
        var logical = store.DiffLogical(s0, g4);
        Check(logical.Select(c => c.RelativePath).SequenceEqual(["app.txt", "notes.txt"]), "logical diff compares whole trees");
        Check(logical.Single(c => c.RelativePath == "app.txt").After?.Sha256 == all.Versions[0].Entry?.Sha256 &&
            logical.Single(c => c.RelativePath == "notes.txt").After is null, "logical diff carries entries and deletions");
        var fileDiff = store.DiffFile(s0, g4, "app.txt");
        Check(fileDiff.Status == FileDiffStatus.Ok && fileDiff.Lines.Select(l => (l.Change, l.Text)).SequenceEqual([
            (FileDiffChange.Added, "TWO"), (FileDiffChange.Removed, "two"), (FileDiffChange.Added, "four")]),
            "file diff reports additions and removals");
        Check(fileDiff.Lines[0].ToLine == 2 && fileDiff.Lines[1].FromLine == 2 && fileDiff.Lines[2].ToLine == 4 && fileDiff.Lines[0].FromLine is null,
            "diff line numbers are one-based per side");
        var withEqual = store.DiffFile(s0, g4, "app.txt", new() { IncludeEqual = true });
        Check(withEqual.Lines.Count == 5 && withEqual.Lines[0].Change == FileDiffChange.Equal && withEqual.Lines[0].FromLine == 1 && withEqual.Lines[0].ToLine == 1,
            "equal lines are optional");
        var deletedDiff = store.DiffFile(g4, s0, "notes.txt");
        Check(deletedDiff.Status == FileDiffStatus.Ok && deletedDiff.Lines.Count == 2 &&
            deletedDiff.Lines.All(l => l.Change == FileDiffChange.Added && l.FromLine is null), "a path absent on one side compares against an empty file");

        // ---------------------------------------------------------------- retention and expiry
        var collected = store.CollectGarbage(new() { KeepLast = 1, KeepClosedWorkspaces = false });
        Check(collected.ExpiredSnapshots == 4 && store.GetRevision(s0).DataReclaimed && store.GetRevision(g2).DataReclaimed &&
            !store.GetRevision(g4).DataReclaimed, "garbage collection expires generations beyond the distance bound");
        Check(store.Manifest(s0).GetEntry("app.txt") is not null, "expired generations keep their metadata");
        try { store.OpenRead(g2, "app.txt"); throw new Exception("reclaimed generation streamed"); }
        catch (InvalidOperationException) { Check(true, "OpenRead refuses a generation marked reclaimed"); }
        Check(File.Exists(P($"store/generations/{g2.Value}/files/app.txt")) && !store.CanReadVersion(g2, "app.txt") &&
            !store.CanReadVersion(g1, "app.txt") && !store.CanReadVersion(s0, "carried.txt"),
            "an explicitly expired generation is never served, even while another generation still shares its payload file");
        try { store.OpenFileVersion(g2, "app.txt"); throw new Exception("expired generation opened"); }
        catch (InvalidOperationException) { Check(store.Head("main") == g4, "an expired generation refuses to open a shared payload file"); }
        Check(store.CanReadVersion(g4, "app.txt") && store.CanReadVersion(g4, "carried.txt") &&
            Text(store.OpenFileVersion(g4, "app.txt")) == "one\nTWO\nthree\nfour\n" &&
            Text(store.OpenFileVersion(g4, "carried.txt")) == "carried\n",
            "a retained generation reads payloads owned by expired generations: generation expiry is not owner expiry");
        var afterGc = store.GetFileHistory("main", "app.txt", new() { IncludeUnchanged = true });
        Check(afterGc.Versions.Select(v => v.Generation).SequenceEqual([g4, g3, g2, g1, s0]) && afterGc.Stop == HistoryStop.Root,
            "history metadata survives payload reclamation");
        Check(afterGc.Versions.Select(v => v.ContentReadable).SequenceEqual([true, false, false, false, false]) &&
            afterGc.Versions.Select(v => v.DataReclaimed).SequenceEqual([false, true, true, true, true]),
            "only a retained generation reports readable content and each record carries its own expiry marker");
        var gcContents = store.GetFileContents("main", "app.txt", new() { Limit = 0 });
        Check(gcContents.Versions.Select(v => v.Generation).SequenceEqual([g2, g1, s0]) && gcContents.Versions.All(v => !v.Readable),
            "content versions anchored at expired generations are not reported as readable");
        var gcBlame = store.GetFileBlame("main", "app.txt");
        Check(gcBlame.Status == BlameStatus.Ok && !gcBlame.Complete && gcBlame.Stop is null && gcBlame.Note is not null &&
            gcBlame.Lines.All(l => l.Origin == BlameOrigin.Unverified && l.Generation == g4),
            "blame across an expired version is unverified instead of guessed");
        Check(store.DiffLogical(s0, g4).Select(c => c.RelativePath).SequenceEqual(["app.txt", "notes.txt"]),
            "logical diff needs metadata only");
        Check(store.DiffFile(s0, g4, "app.txt").Status == FileDiffStatus.ContentUnavailable, "file diff reports unavailable content");

        // ---------------------------------------------------------------- single file restore with head CAS
        try { store.RestoreFile("main", g4, "app.txt", g1); throw new Exception("expired restore"); }
        catch (InvalidOperationException) { Check(store.Head("main") == g4, "restoring from an expired generation fails without touching the head"); }
        try { store.RestoreFile("main", g4, "carried.txt", s0); throw new Exception("expired owner restore"); }
        catch (InvalidOperationException) { Check(store.Head("main") == g4, "a payload shared with the head does not make its expired generation restorable"); }
        GenerationId g5;
        using (var work2 = store.Fork("main", P("work2")))
        {
            File.WriteAllText(P("work2/carried.txt"), "changed\n");
            Directory.CreateDirectory(P("work2/sub/deep"));
            File.WriteAllText(P("work2/sub/deep/new.txt"), "deep\n");
            g5 = work2.Checkpoint().Id;
            Check(store.Publish(work2, "main", g4).Published, "publish restore fixture");
        }
        GenerationId g6;
        using (var work3 = store.Fork("main", P("work3")))
        {
            File.WriteAllText(P("work3/carried.txt"), "second\n");
            File.Delete(P("work3/sub/deep/new.txt"));
            g6 = work3.Checkpoint().Id;
            Check(store.Publish(work3, "main", g5).Published, "publish a later revision to restore away from");
        }
        var restored = store.RestoreFile("main", g6, "carried.txt", g5);
        Check(restored.Published && restored.Changed && restored.Head != g6 && store.Head("main") == restored.Head,
            "restore commits a new generation on the expected head");
        Check(Text(store.OpenRead(restored.Head, "carried.txt")) == "changed\n" && store.Manifest(restored.Head).GetEntry("carried.txt")?.Length == 8,
            "restore writes the selected version's bytes");
        var stale = store.RestoreFile("main", g6, "carried.txt", g5);
        Check(!stale.Published && !stale.Changed && stale.Head == restored.Head && store.Head("main") == restored.Head,
            "a stale expected head fails closed and changes nothing");
        var same = store.RestoreFile("main", restored.Head, "dir/nested.txt", g5);
        Check(same.Published && !same.Changed && same.Head == restored.Head, "restoring an identical entry is a no-op");
        var fetched = store.RestoreFile("main", restored.Head, "sub/deep/new.txt", g5);
        Check(fetched.Published && fetched.Changed && Text(store.OpenRead(fetched.Head, "sub/deep/new.txt")) == "deep\n",
            "restore brings back a file that the current head no longer has");
        var deleteRestore = store.RestoreFile("main", fetched.Head, "sub/deep/new.txt", g6);
        Check(deleteRestore.Published && deleteRestore.Changed && deleteRestore.Head != fetched.Head &&
            store.Manifest(deleteRestore.Head).GetEntry("sub/deep/new.txt") is null, "restoring absence commits a deletion");
        var absentAgain = store.RestoreFile("main", deleteRestore.Head, "sub/deep/new.txt", g6);
        Check(absentAgain.Published && !absentAgain.Changed && absentAgain.Head == deleteRestore.Head,
            "restoring absence of an already absent path is a no-op");
        GenerationId g7;
        using (var work4 = store.Fork("main", P("work4")))
        {
            Directory.Delete(P("work4/sub"), true);
            g7 = work4.Checkpoint().Id;
            Check(store.Publish(work4, "main", deleteRestore.Head).Published, "publish a head without the parent directories");
        }
        var recreated = store.RestoreFile("main", g7, "sub/deep/new.txt", g5);
        Check(recreated.Published && recreated.Changed && store.Manifest(recreated.Head).GetEntry("sub/deep/new.txt")?.Kind == EntryKind.File &&
            store.Manifest(recreated.Head).GetEntry("sub")?.Kind == EntryKind.Directory && Text(store.OpenRead(recreated.Head, "sub/deep/new.txt")) == "deep\n",
            "missing parent directories are created in the same change set");
        GenerationId g8;
        using (var work5 = store.Fork("main", P("work5")))
        {
            Directory.Delete(P("work5/sub"), true);
            g8 = work5.Checkpoint().Id;
            Check(store.Publish(work5, "main", recreated.Head).Published, "publish another head without the parent directories");
        }
        try { store.RestoreFile("main", g8, "sub/deep/new.txt", g5, new() { CreateMissingDirectories = false }); throw new Exception("created parents"); }
        catch (DirectoryNotFoundException) { Check(store.Head("main") == g8, "CreateMissingDirectories=false refuses to invent parents"); }
        try { store.RestoreFile("main", g8, "dir", g5); throw new Exception("restored a directory"); }
        catch (NotSupportedException) { Check(store.Head("main") == g8, "only regular file versions are restored"); }
        try { store.RestoreFile("main", g8, "carried.txt", new GenerationId(new string('0', 32))); throw new Exception("restored a missing generation"); }
        catch (FileNotFoundException) { Check(store.Head("main") == g8, "a missing source generation is reported"); }

        // ---------------------------------------------------------------- diff budget and binary inputs
        using (var work6 = store.Fork("main", P("work6")))
        {
            File.WriteAllText(P("work6/multi.txt"), "a\nb\nc\nd\n");
            var d1 = work6.Checkpoint().Id;
            Check(store.Publish(work6, "main", g8).Published, "publish diff fixture");
            File.WriteAllText(P("work6/multi.txt"), "w\nx\ny\nz\n");
            var d2 = work6.Checkpoint().Id;
            File.WriteAllBytes(P("work6/blob.bin"), [1, 0, 2]);
            var d3 = work6.Checkpoint().Id;
            Check(store.Publish(work6, "main", d1).Published, "publish rewritten fixture");
            var limited = store.GetFileBlame(d2, "multi.txt", new() { MaxDiffCells = 0 });
            Check(limited.Status == BlameStatus.Ok && !limited.Complete && limited.Stop == HistoryStop.Limit && limited.Note is not null &&
                limited.Lines.Count == 4 && limited.Lines.All(l => l.Origin == BlameOrigin.DiffLimit && l.Generation == d2),
                "an exhausted diff budget is reported instead of guessed");
            var rewritten = store.GetFileBlame(d2, "multi.txt");
            Check(rewritten.Complete && rewritten.Lines.Select(l => l.Generation).SequenceEqual([d2, d2, d2, d2]),
                "a rewritten file attributes every line to its writer");
            Check(store.GetFileBlame(d3, "blob.bin").Status == BlameStatus.NotText && store.DiffFile(d2, d3, "blob.bin").Status == FileDiffStatus.NotText,
                "binary payloads are refused by blame and file diff");
        }

        // ---------------------------------------------------------------- merge lineage boundaries
        Directory.CreateDirectory(P("merge-source"));
        File.WriteAllText(P("merge-source/m.txt"), "one\ntwo\nthree\nfour\n");
        File.WriteAllText(P("merge-source/solo.txt"), "s0\n");
        var merge = SnapshotStore.Open(P("merge-store"));
        var m0 = merge.Initialize("trunk", P("merge-source"));
        using var ours = merge.Fork("trunk", P("merge-ours"));
        using var theirs = merge.Fork("trunk", P("merge-theirs"));
        File.WriteAllText(P("merge-ours/m.txt"), "one\ntwo-ours\nthree\nfour\n");
        var oursGen = ours.Checkpoint().Id;
        File.WriteAllText(P("merge-theirs/m.txt"), "one\ntwo\nthree\nfour\ntheirs-extra\n");
        File.WriteAllText(P("merge-theirs/solo.txt"), "s1\n");
        var theirsGen = theirs.Checkpoint().Id;
        Check(merge.Publish(theirs, "trunk", m0).Published, "publish the merged side");
        var rules = new MergeRules().Add("m.txt", MergeStrategy.ContentMerge);
        rules.ContentMerger = input =>
        {
            input.Output.Write(Encoding.UTF8.GetBytes("one\ntwo-ours\nthree\nfour\ntheirs-extra\n"));
            return MergeOutput.Written;
        };
        var published = merge.Publish(ours, "trunk", theirsGen, rules);
        var merged = published.Head;
        Check(published.Published && merge.GetRevision(merged).LogicalParents.SequenceEqual([oursGen, theirsGen]),
            "a merge generation records both logical parents");
        var mergeBlame = merge.GetFileBlame(merged, "m.txt");
        Check(mergeBlame.Complete && mergeBlame.Stop == HistoryStop.Root &&
            mergeBlame.Lines.Select(l => l.Text).SequenceEqual(["one", "two-ours", "three", "four", "theirs-extra"]),
            "blame follows a merged file line by line");
        Check(mergeBlame.Lines.Select(l => l.Generation).SequenceEqual([m0, oursGen, m0, m0, theirsGen]),
            "lines from the merged side are proven in that side's history");
        Check(mergeBlame.Lines.Select(l => l.MergeParent).SequenceEqual([null, null, null, null, theirsGen]),
            "only lines taken from the second parent carry a merge marker");
        var mainlineBlame = merge.GetFileBlame(merged, "m.txt", new() { FollowMergedParents = false });
        Check(mainlineBlame.Complete && mainlineBlame.Lines.Select(l => l.Generation).SequenceEqual([m0, oursGen, m0, m0, merged]) &&
            mainlineBlame.Lines.All(l => l.MergeParent is null),
            "FollowMergedParents=false attributes merged lines to the merge generation");
        var mergeHistory = merge.GetFileHistory(merged, "m.txt");
        Check(mergeHistory.Versions.Select(v => (v.Generation, v.Change, v.MergeParent)).SequenceEqual([
            (merged, FileChangeKind.Modified, (GenerationId?)null), (oursGen, FileChangeKind.Modified, null), (m0, FileChangeKind.Created, null)]),
            "history of a content-merged file follows the first parent and reports the change at the merge");
        Check(mergeHistory.Versions[0].IsMerge && mergeHistory.Versions[0].LogicalParents.Count == 2, "a merge record exposes both parents");
        var soloHistory = merge.GetFileHistory(merged, "solo.txt");
        Check(soloHistory.Versions.Select(v => (v.Generation, v.Change, v.MergeParent)).SequenceEqual([
            (merged, FileChangeKind.Unchanged, (GenerationId?)theirsGen), (theirsGen, FileChangeKind.Modified, null), (m0, FileChangeKind.Created, null)]),
            "history follows the second parent when the path state matches it and shows the lineage switch");
        var lists = merge.ListGenerations("trunk", new() { Limit = 0 });
        Check(lists.Generations.Select(r => r.Id).SequenceEqual([merged, oursGen, m0]) && lists.Stop == HistoryStop.Root,
            "the generation list stays on the mainline and exposes both merge parents");
        Check(lists.Generations[0].LogicalParents.SequenceEqual([oursGen, theirsGen]) && lists.Generations[1].LogicalParents.SequenceEqual([m0]),
            "merge rows keep both parent ids for explicit side queries");
        var side = merge.GetFileHistory(theirsGen, "m.txt");
        Check(side.Versions.Select(v => (v.Generation, v.Change)).SequenceEqual([(theirsGen, FileChangeKind.Modified), (m0, FileChangeKind.Created)]),
            "a side branch is queried by its own generation id");

        // ---------------------------------------------------------------- rename boundary
        Directory.CreateDirectory(P("rename-source"));
        File.WriteAllText(P("rename-source/old-name.txt"), "payload\n");
        var renameStore = SnapshotStore.Open(P("rename-store"));
        var r0 = renameStore.Initialize("main", P("rename-source"));
        using (var rw = renameStore.Fork("main", P("rename-work")))
        {
            // The first checkpoint binds live workspace identities; the rename then reuses the stored payload.
            rw.Checkpoint();
            File.Move(P("rename-work/old-name.txt"), P("rename-work/new-name.txt"));
            var r1 = rw.Checkpoint().Id;
            Check(renameStore.Publish(rw, "main", r0).Published, "publish a rename");
            var oldHistory = renameStore.GetFileHistory("main", "old-name.txt");
            Check(oldHistory.Versions.Select(v => (v.Generation, v.Change)).SequenceEqual([(r1, FileChangeKind.Deleted), (r0, FileChangeKind.Created)]),
                "a rename is a deletion at the old name, never followed silently");
            var newHistory = renameStore.GetFileHistory("main", "new-name.txt");
            Check(newHistory.Versions.Select(v => (v.Generation, v.Change)).SequenceEqual([(r1, FileChangeKind.Created)]) &&
                newHistory.Versions[0].Entry is not null, "a rename is a creation at the new name");
            if (OperatingSystem.IsWindows())
                Check(newHistory.Versions[0].PayloadPath == "old-name.txt" && newHistory.Versions[0].Owner == r0 && newHistory.Versions[0].ContentReadable,
                    "payload provenance names the original owner path without inventing a rename chain");
            Check(Text(renameStore.OpenFileVersion(r1, "new-name.txt")) == "payload\n" && Text(renameStore.OpenRead(r0, "old-name.txt")) == "payload\n",
                "the renamed bytes stay reachable through their owner and the original generation still owns them");
        }

        // ---------------------------------------------------------------- large legacy manifest lookups
        {
            string legacy = P("legacy-large");
            Directory.CreateDirectory(legacy);
            string platform = OperatingSystem.IsWindows() ? "Windows" : "Unix";
            File.WriteAllText(Path.Combine(legacy, "format"), JsonSerializer.Serialize("FuFuReFS.Store/1/" + platform));
            var id = new GenerationId(Guid.NewGuid().ToString("N"));
            var folder = Directory.CreateDirectory(Path.Combine(legacy, "generations", id.Value));
            const int count = 4097;
            var updates = new List<object>(count);
            for (int i = 0; i < count; i++)
            {
                // "wanted.txt" sorts after every filler name but sits first, so a binary search cannot find it.
                string name = i == 0 ? "wanted.txt" : $"n{i:D5}.txt";
                var entry = new TreeEntry(name, EntryKind.File, 1, 637000000000000000L, Sha256: new string('A', 64));
                updates.Add(new { Entry = entry, Owner = id, Attributes = FileAttributes.Normal, Policy = EntryPolicy.Track });
            }
            var old = new { Id = id, Parent = (GenerationId?)null, Depth = 0, PolicyVersion = "1", Updates = updates, Removed = Array.Empty<string>() };
            using var data = new MemoryStream();
            using (var zip = new BrotliStream(data, CompressionLevel.Fastest, true)) JsonSerializer.Serialize(zip, old);
            using (var manifest = File.Create(Path.Combine(folder.FullName, "manifest.bin")))
            {
                manifest.Write("FFGEN\x01"u8);
                manifest.Write(SHA256.HashData(data.ToArray()));
                manifest.Write(data.ToArray());
            }
            var migrated = SnapshotStore.Open(legacy);
            var legacyPage = migrated.GetFileHistory(id, "wanted.txt");
            Check(legacyPage.Versions.Count == 1 && legacyPage.Versions[0].Entry?.RelativePath == "wanted.txt" &&
                legacyPage.Versions[0].Change == FileChangeKind.Unverified && legacyPage.Stop == HistoryStop.Truncated,
                "a large unsorted legacy manifest still resolves its names instead of reporting absence");
            Check(migrated.GetFileHistory(id, "n04000.txt").Versions.Count == 1 && migrated.GetFileHistory(id, "absent.txt").Versions.Count == 0,
                "a large legacy lookup still distinguishes present and absent names");
        }
    }
}
