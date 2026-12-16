using System.Text;
using FuFuReFS.Store;

internal static class EngineChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));
    private static string Read(SnapshotStore store, GenerationId id, string path)
    {
        using var reader = new StreamReader(store.OpenRead(id, path));
        return reader.ReadToEnd();
    }
    internal static void Run(string root)
    {
        var adjacent = TextMerge.Preview(Bytes("\uFEFFa\r\nb\r\nc"), Bytes("\uFEFFx\r\nb\r\nc"), Bytes("\uFEFFa\r\ny\r\nc"));
        Check(adjacent.HasBom && adjacent.Text == "x\r\ny\r\nc" && adjacent.Conflicts.Count == 0, "merge3 adjacent changes preserve BOM, CRLF and EOF");
        var overlap = TextMerge.Preview(Bytes("1\n2\n3\n"), Bytes("left\n3\n"), Bytes("1\nright\n"));
        Check(overlap.Conflicts is [{ StartLine: 1, RemovedLines: 3 }] && overlap.Text.Contains("<<<<<<< ours"), "merge3 overlapping ranges form a single conflict");
        var same = TextMerge.Preview(Bytes("a\nb"), Bytes("a\nx\nb"), Bytes("a\nx\nb"));
        Check(same.Text == "a\nx\nb" && same.Conflicts.Count == 0, "merge3 identical insertions collapse");
        using var sink = new MemoryStream();
        Check(TextMerge.Merge(new("p", Bytes("a"), Bytes("\0"), Bytes("x"), sink)) == MergeOutput.Conflict && sink.Length == 0,
            "merge3 declines binary inputs before writing");
        string dir = Directory.CreateDirectory(Path.Combine(root, "base", "old")).FullName;
        File.WriteAllText(Path.Combine(dir, "file"), "first\nmiddle\nlast");
        byte[] big = new byte[2 << 20];
        new Random(37).NextBytes(big);
        File.WriteAllBytes(Path.Combine(root, "base", "big"), big);
        var options = new StoreOptions { UsePageIndex = true, ShareWholeFiles = true, PersistSmallFileHints = true };
        var db = SnapshotStore.Open(Path.Combine(root, "store"), options);
        var initial = db.Initialize("main", Path.Combine(root, "base"));
        var identity = db.GetLogicalId(initial, "old/file");
        db.CreateBranch("rename", initial);
        using var move = db.BeginChanges("rename", initial);
        move.CreateDirectory("parent");
        move.Move("old", "parent/new");
        move.EditText("parent/new/file", "first", "one");
        var moved = move.Commit().Head;
        using var edit = db.BeginChanges("main", initial);
        edit.EditText("old/file", "last", "three");
        edit.Write("old/added", "added"u8);
        var changed = edit.Commit().Head;
        var merge = db.MergeBranches("rename", "main", changed, MergeRules.AutoText, expectedSource: moved);
        Check(merge.Published && Read(db, merge.Head, "parent/new/file") == "one\nmiddle\nthree" &&
            Read(db, merge.Head, "parent/new/added") == "added", "directory relocation carries concurrent edits and additions");
        var history = db.TraceIdentity(merge.Head, "parent/new/file");
        Check(identity != null && history.Count == 3 && history.All(v => v.LogicalId == identity) &&
            history[^1].Entry.RelativePath == Path.Combine("old", "file"), "identity crosses merge, change and move");
        db.CreateBranch("other", initial);
        using var second = db.BeginChanges("other", initial);
        second.Move("old", "another");
        var alternate = second.Commit().Head;
        Check(!db.MergeBranches("rename", "other", alternate).Published && db.Head("other") == alternate, "divergent moves block publication");
        var divergent = MergeSession.Open(db, "rename", "other", alternate, moved);
        divergent.Resolve("another", MergeSessionAction.Ours);
        try { divergent.Resolve("parent/new", MergeSessionAction.Theirs); throw new Exception("duplicate logical ID accepted"); }
        catch (InvalidOperationException) { Check(divergent.Resolutions.Count == 1, "a divergent identity cannot survive twice"); }
        foreach (string path in divergent.Pending.ToArray()) divergent.Resolve(path, MergeSessionAction.Ours);
        var settled = MergeSession.Restore(db, divergent.Export()).Apply();
        Check(settled.Published && db.GetLogicalId(settled.Head, "another/file") == identity &&
            db.GetLogicalId(settled.Head, "parent/new/file") == null, "divergent moves resume at the actual destination names");
        db.CreateBranch("overlap-left", initial);
        db.CreateBranch("overlap-right", initial);
        using var a = db.BeginChanges("overlap-left", initial);
        using var b = db.BeginChanges("overlap-right", initial);
        a.EditText("old/file", "first", "1");
        b.EditText("old/file", "first", "2");
        var session = MergeSession.Open(db, "overlap-right", "overlap-left", a.Commit().Head, b.Commit().Head, MergeRules.AutoText);
        Check(!session.Apply(TextMerge.Merge).Published && session.Pending.Count == 1, "declined text merge becomes a pending conflict");
        session.ResolveContent("old/file", "manual"u8);
        var resolved = MergeSession.Restore(db, session.Export()).Apply();
        Check(resolved.Published && Read(db, resolved.Head, "old/file") == "manual", "explicit resolution resumes after a declined text merge");
        using var many = db.BeginChanges("main", merge.Head);
        many.CreateDirectory("rows");
        for (int i = 0; i < 610; i++) many.Write($"rows/f{i:D4}", "small"u8);
        many.Write("same", big);
        many.Copy("same", "alias");
        var bulk = many.Commit().Head;
        Check(db.GetLogicalId(bulk, "alias") != db.GetLogicalId(bulk, "same") &&
            Directory.EnumerateFiles(Path.Combine(db.Root, "generations", bulk.Value, "files"), "*", SearchOption.AllDirectories).Count() == 1,
            "whole file catalog reuses existing large owner and folds identical writes without aliasing identity");
        var index = db.BuildPageIndex(bulk);
        using var one = db.BeginChanges("main", bulk);
        one.Write("rows/f0345", "changed"u8);
        var current = one.Commit().Head;
        var next = db.BuildPageIndex(current);
        Check(index.Pages >= 3 && next.Incremental && next.RewrittenPages == 1 && next.SharedPages == index.Pages - 1, "paged index rewrites only the touched leaf");
        db = SnapshotStore.Open(db.Root, options);
        var first = db.ReadDirectoryPage(current, "rows", count: 320);
        var rest = db.ReadDirectoryPage(current, "rows", first.NextAfter, 320);
        Check(first.Entries.Count == 320 && rest.Entries.Count == 290 && rest.NextAfter == null &&
            Read(db, current, "rows/f0345") == "changed", "cold directory pagination and point reads follow verified leaves");
        void CheckCursor() => Check(db.ReadDirectoryPage(current, "rows", "rows/f0255", 256).Entries[0].RelativePath ==
            Path.Combine("rows", "f0256"), "a slash-delimited cursor advances exactly once");
        CheckCursor();
        var pages = Path.Combine(db.Root, "locks", "pages-v1");
        foreach (var page in Directory.EnumerateFiles(pages, "*.leaf")) File.WriteAllBytes(page, [1]);
        Check(Read(db, current, "rows/f0345") == "changed" && db.ReadDirectoryPage(current, "rows").Entries.Count == 256,
            "a damaged page falls back to the v2 manifest");
        db.DropPageIndexes();
        CheckCursor();
        string draftDir = Path.Combine(root, "compact");
        var draft = db.OpenCompactWorkspace("main", current, draftDir);
        var start = draft.Head();
        try { draft.ReplaceRange(start.Revision, "big", long.MaxValue, 0, Stream.Null); throw new Exception("out of range draft edit accepted"); }
        catch (ArgumentOutOfRangeException) { Check(!Directory.EnumerateFiles(Path.Combine(draftDir, "large", "files")).Any(), "invalid splice stages no objects"); }
        if (OperatingSystem.IsWindows())
        {
            try { draft.Write(start.Revision, "BIG", Stream.Null); throw new Exception("wrong-case draft accepted"); }
            catch (IOException) { Check(draft.Head().Revision == start.Revision, "compact writes check exact spelling before staging"); }
        }
        var packed = draft.WriteBatch(start.Revision, new Dictionary<string, ReadOnlyMemory<byte>> { ["first"] = "tiny"u8.ToArray(), ["second"] = "tiny"u8.ToArray() });
        var spliced = draft.ReplaceRange(packed.Revision, "big", 7, 3, Bytes("abc"));
        var again = draft.ReplaceRange(spliced.Revision, "big", 4567, 1, Bytes("z"));
        try { draft.Publish(spliced.Revision); throw new Exception("stale draft accepted"); }
        catch (InvalidOperationException) { Check(db.Head("main") == current, "stale draft CAS rejected"); }
        draft = db.OpenCompactWorkspace("main", current, draftDir);
        draft.Collect();
        string data = Directory.GetFiles(Path.Combine(draftDir, "small", "packs"), "*.pack").Single();
        var original = File.ReadAllBytes(data);
        File.SetAttributes(data, FileAttributes.Normal);
        File.WriteAllBytes(data, "bad!"u8.ToArray());
        try { draft.Publish(again.Revision); throw new Exception("damaged pack published"); }
        catch (InvalidDataException)
        {
            Check(db.Head("main") == current && draft.Head().Revision == again.Revision,
                "a corrupt packed slice aborts the whole publication and preserves the draft");
        }
        File.WriteAllBytes(data, original);
        File.SetAttributes(data, FileAttributes.ReadOnly);
        var published = draft.Publish(again.Revision);
        "abc"u8.CopyTo(big.AsSpan(7));
        big[4567] = (byte)'z';
        using var bytes = new MemoryStream();
        using (var file = db.OpenRead(published.Head, "big")) file.CopyTo(bytes);
        Check(published.Published && bytes.ToArray().SequenceEqual(big) && Read(db, published.Head, "first") == "tiny" &&
            Read(db, published.Head, "second") == "tiny" && !draft.Publish(again.Revision).Published, "packed and extent drafts reopen, collect and publish atomically only once");
    }
}
