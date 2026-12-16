using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

internal static class WorkspaceQueryChecks
{
    public static void Run(string root)
    {
        Directory.CreateDirectory(root);
        Reads(Path.Combine(root, "reads"));
        Listings(Path.Combine(root, "listings"));
        Search(Path.Combine(root, "search"));
        Timeout(Path.Combine(root, "timeout"));
        Resume(Path.Combine(root, "resume"));
        LinkGuards(Path.Combine(root, "links"));
        Integrity(Path.Combine(root, "integrity"));
        Live(Path.Combine(root, "live"));
        Console.WriteLine("PASS workspace queries");
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new Exception("Workspace queries: " + message);
        Console.WriteLine("PASS workspace queries: " + message);
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Workspace queries: " + message);
    }

    private static LogicalWorkspace OpenTree(string root, string source)
    {
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        store.Initialize("main", source);
        return store.OpenLogicalWorkspace("main");
    }

    private static void Reads(string root)
    {
        const string lines = "\uFEFFone\r\ntwo\nthree\rfour";
        byte[] bad = [0x66, 0xFF, 0x0A];
        var builder = new StringBuilder();
        for (int i = 0; i < 500; i++) builder.Append("line-").Append(i.ToString("000")).Append('\n');
        string numbered = builder.ToString();
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "lines.txt"), lines);
        File.WriteAllBytes(Path.Combine(source, "bad.txt"), bad);
        File.WriteAllText(Path.Combine(source, "numbered.txt"), numbered);
        File.WriteAllText(Path.Combine(source, "long.txt"), new string('x', 1000) + "\ntail\n");
        File.WriteAllText(Path.Combine(source, "wide.txt"), "中中中中中中\n");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "sub", "nested.txt"), "nested");
        using var view = OpenTree(root, source);

        int length = Encoding.UTF8.GetByteCount(lines);
        var head = view.ReadBytes("lines.txt", 0, 6);
        Require(head.Data.SequenceEqual("\uFEFFone"u8.ToArray()) && head.TotalLength == length && head.Offset == 0 && !head.AtEnd &&
            head.Path == "lines.txt" && head.Snapshot.Source == WorkspaceQuerySource.Logical && head.Snapshot.Generation == view.Head &&
            head.Snapshot.Branch == "main" && head.Snapshot.Stamp.Length > 0,
            "byte ranges expose the stored bytes, length and snapshot");
        var tail = view.ReadBytes("lines.txt", length - 3, 10);
        Require(tail.Data.SequenceEqual(Encoding.UTF8.GetBytes("our")) && tail.AtEnd && tail.TotalLength == length,
            "byte ranges end at the file length");
        var beyond = view.ReadBytes("lines.txt", length, 8);
        Require(beyond.Data.Length == 0 && beyond.AtEnd && beyond.Offset == length, "a range at the end is empty");
        var zero = view.ReadBytes("lines.txt", 2, 0);
        Require(zero.Data.Length == 0 && !zero.AtEnd && zero.Offset == 2, "a zero-length range reports its offset");
        var whole = view.ReadBytes("lines.txt", 0, length + 100);
        Require(whole.Data.Length == length && whole.AtEnd, "a range past the end is clipped");
        Throws<ArgumentOutOfRangeException>(() => view.ReadBytes("lines.txt", -1, 1), "negative byte offsets");
        Throws<ArgumentOutOfRangeException>(() => view.ReadBytes("lines.txt", 0, -1), "negative byte counts");
        Throws<FileNotFoundException>(() => view.ReadBytes("missing.txt"), "missing files");
        Throws<FileNotFoundException>(() => view.ReadBytes("sub"), "directories are not files");
        Throws<ArgumentException>(() => view.ReadBytes("../lines.txt"), "paths outside the tree");
        Throws<ArgumentException>(() => view.ReadBytes("sub/../lines.txt"), "unnormalized paths");

        var expected = new List<string>();
        foreach (var span in lines.AsSpan(1).EnumerateLines()) expected.Add(span.ToString());
        var first = view.ReadLines("lines.txt");
        Require(expected.Count == 4 && expected[0] == "one" && first.Lines.Count == 4 && first.Next == null && first.StartLine == 1 &&
            first.Path == "lines.txt" && first.Snapshot.Generation == view.Head &&
            first.Lines.Select(line => line.Text).SequenceEqual(expected) &&
            first.Lines.Select(line => line.Number).SequenceEqual([1, 2, 3, 4]),
            "line reads skip the preamble and split like EnumerateLines");
        var middle = view.ReadLines("lines.txt", startLine: 3);
        Require(middle.StartLine == 3 && middle.Lines.Count == 2 && middle.Lines[0] == new WorkspaceTextLine(3, "three") &&
            middle.Lines[1] == new WorkspaceTextLine(4, "four") && middle.Next == null, "line reads honor the start line");
        var none = view.ReadLines("lines.txt", startLine: 99);
        Require(none.Lines.Count == 0 && none.Next == null && !none.HasMore, "a start line beyond the file is empty");
        Throws<InvalidDataException>(() => view.ReadLines("bad.txt"), "invalid UTF-8 lines are refused");
        Throws<ArgumentException>(() => view.ReadLines("../lines.txt"), "line reads reject escaping paths");
        Throws<ArgumentOutOfRangeException>(() => view.ReadLines("lines.txt", maxLines: 0), "line page sizes must be positive");
        var clipped = view.ReadLines("long.txt", 1, 10, 16);
        Require(clipped.Lines.Count == 1 && clipped.Lines[0] == new WorkspaceTextLine(1, new string('x', 16), true) && clipped.Next != null,
            "an oversized line is clipped to the byte budget and flagged");
        var afterClip = view.ReadLines(clipped.Next!);
        Require(afterClip.Lines.Single() == new WorkspaceTextLine(2, "tail") && afterClip.Next == null && !afterClip.Lines[0].Truncated,
            "the line after a clipped line starts the next page");
        var wide = view.ReadLines("wide.txt", 1, 500, 8);
        Require(wide.Lines.Single() == new WorkspaceTextLine(1, "中中", true) && wide.Next == null,
            "clipping never splits a UTF-8 character");

        var collected = new List<WorkspaceTextLine>();
        var page = view.ReadLines("numbered.txt", 1, 100, 1 << 20);
        Require(page.Lines.Count == 100 && page.Next != null && page.Next.NextLine == 101 && page.Next.Path == "numbered.txt" &&
            page.Lines[99] == new WorkspaceTextLine(100, "line-099"), "line pages continue after the last returned line");
        collected.AddRange(page.Lines);
        int pages = 1;
        while (page.Next != null)
        {
            page = view.ReadLines(page.Next);
            collected.AddRange(page.Lines);
            pages++;
        }
        Require(pages == 5 && collected.Count == 500 &&
            collected.Select((line, index) => line == new WorkspaceTextLine(index + 1, "line-" + index.ToString("000"))).All(ok => ok),
            "counted line pages cover the file exactly once");
        var small = view.ReadLines("numbered.txt", 1, 500, 8);
        Require(small.Lines.Count == 1 && small.Lines[0] == new WorkspaceTextLine(1, "line-000") && small.Next != null,
            "the byte budget stops before the next line");
        var second = view.ReadLines(small.Next!);
        Require(second.Lines.Count == 1 && second.Lines[0] == new WorkspaceTextLine(2, "line-001") && second.Next != null,
            "byte budget pages resume at the next line");

        var stale = view.ReadLines("numbered.txt", 1, 10, 1 << 20);
        Require(stale.Next != null, "a stale line cursor is available");
        Throws<ArgumentException>(() => view.ReadLines(stale.Next! with { Path = "lines.txt" }), "line cursors bind their file and limits");
        Throws<ArgumentException>(() => view.ReadLines(stale.Next! with { MaxLines = 11 }), "line cursors bind their page limits");
        using (var batch = view.BeginChanges())
        {
            batch.Write("lines.txt", "changed"u8);
            Require(batch.Commit().Published, "publish a change");
        }
        Throws<InvalidOperationException>(() => view.ReadLines(stale.Next!), "line cursors are bound to one generation");
        Require(view.ReadBytes("lines.txt").Data.SequenceEqual("changed"u8.ToArray()), "reads observe the new generation");
    }

    private static void Listings(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        foreach (string path in new[] { "a.txt", "b.md", "c.txt", Path.Combine("docs", "readme.md"), Path.Combine("docs", "guide.txt"),
            Path.Combine("docs", "img", "x.png"), Path.Combine("src", "app.cs"), Path.Combine("src", "util.cs"),
            Path.Combine("src", "deep", "notes.txt") })
        {
            string full = Path.Combine(source, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, path);
        }
        using var view = OpenTree(root, source);

        var expectedRoot = view.ListDirectory();
        var page = view.ListDirectoryPage("", 2);
        Require(page.Path == "" && page.TotalEntries == expectedRoot.Count && page.Entries.Count == 2 && page.Next is { PageSize: 2 } &&
            page.Entries.Select(entry => entry.RelativePath).SequenceEqual(["a.txt", "b.md"]) &&
            page.Snapshot.Source == WorkspaceQuerySource.Logical && page.Snapshot.Generation == view.Head,
            "directory pages list children in ordinal order");
        var walked = new List<TreeEntry>(page.Entries);
        int pages = 1;
        while (page.Next != null)
        {
            page = view.ListDirectoryPage(page.Next);
            walked.AddRange(page.Entries);
            pages++;
        }
        Require(pages == 3 && walked.Count == expectedRoot.Count && page.Next == null &&
            walked.Select(entry => entry.RelativePath).SequenceEqual(expectedRoot.Select(entry => entry.RelativePath)),
            "directory pages cover every child exactly once");
        var docs = view.ListDirectoryPage("docs", 10);
        Require(docs.TotalEntries == 3 && docs.Next == null && docs.Entries.Select(entry => entry.RelativePath)
                .SequenceEqual([Path.Combine("docs", "guide.txt"), Path.Combine("docs", "img"), Path.Combine("docs", "readme.md")]),
            "directory paths keep manifest form and ordinal order");
        var deep = view.ListDirectoryPage(Path.Combine("src", "deep"));
        Require(deep.Entries.Single().RelativePath == Path.Combine("src", "deep", "notes.txt") && deep.Next == null,
            "nested directories are listed by normalized path");
        Throws<DirectoryNotFoundException>(() => view.ListDirectoryPage("missing"), "missing directories");
        Throws<DirectoryNotFoundException>(() => view.ListDirectoryPage("a.txt"), "files are not directories");
        Throws<ArgumentOutOfRangeException>(() => view.ListDirectoryPage("", 0), "directory page sizes must be positive");
        Throws<ArgumentException>(() => view.ListDirectoryPage("../src"), "escaping directory paths");
        var srcFirst = view.ListDirectoryPage("src", 1);
        Require(srcFirst.Next != null && srcFirst.Entries.Single().RelativePath == Path.Combine("src", "app.cs"),
            "a page size of one returns a cursor");
        Throws<ArgumentException>(() => view.ListDirectoryPage("docs", 10, srcFirst.Next!), "directory cursors bind their directory");
        Throws<ArgumentException>(() => view.ListDirectoryPage("src", 2, srcFirst.Next!), "directory cursors bind their page size");

        var textRequest = new WorkspaceGlobRequest { Include = ["**/*.txt"], Exclude = ["docs/**"], PageSize = 2 };
        var glob = view.GlobPage(textRequest);
        Require(glob.TotalMatches == 3 && glob.Entries.Count == 2 && glob.Next != null && glob.HasMore &&
            glob.Entries.Select(entry => entry.RelativePath).SequenceEqual(["a.txt", "c.txt"]) &&
            glob.Snapshot.Source == WorkspaceQuerySource.Logical, "glob pages honor multiple rules");
        var rest = view.GlobPage(glob.Next!);
        Require(rest.TotalMatches == 3 && rest.Next == null && !rest.HasMore && rest.Snapshot == glob.Snapshot &&
            rest.Entries.Select(entry => entry.RelativePath).SequenceEqual([Path.Combine("src", "deep", "notes.txt")]),
            "glob continuation returns the remaining matches");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["**/*.md"], Exclude = ["docs/**"], PageSize = 2 },
            glob.Next!), "glob cursors bind their rules");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["**/*.txt"], Exclude = ["docs/**"], PageSize = 3 },
            glob.Next!), "glob cursors bind their page size");
        var combined = view.GlobPage(new WorkspaceGlobRequest { Include = ["**/*.txt", "**/*.md"], Exclude = ["src/**"], PageSize = 100 });
        Require(combined.TotalMatches == 5 && combined.Next == null && combined.Entries.Select(entry => entry.RelativePath)
                .SequenceEqual(["a.txt", "b.md", "c.txt", Path.Combine("docs", "guide.txt"), Path.Combine("docs", "readme.md")]),
            "glob unions include rules and removes excludes");
        var directories = view.GlobPage(new WorkspaceGlobRequest { Include = ["docs/**"], Files = false, Directories = true, PageSize = 10 });
        Require(directories.TotalMatches == 2 && directories.Entries.All(entry => entry.Kind == EntryKind.Directory) &&
            directories.Entries.Select(entry => entry.RelativePath).SequenceEqual(["docs", Path.Combine("docs", "img")]),
            "glob lists selected directories without files");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = [] }), "glob requires an include rule");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["/absolute/**"] }), "glob rejects absolute rules");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["../outside/**"] }), "glob rejects escaping rules");
        Throws<ArgumentException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["**"], Files = false }), "glob requires a kind");
        Throws<ArgumentOutOfRangeException>(() => view.GlobPage(new WorkspaceGlobRequest { Include = ["**"], PageSize = 0 }),
            "glob page sizes must be positive");
    }

    private static void Search(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string notes = Directory.CreateDirectory(Path.Combine(source, "notes")).FullName;
        File.WriteAllText(Path.Combine(notes, "one.txt"), "alpha\nbeta\ngamma\nalpha again\n");
        File.WriteAllText(Path.Combine(notes, "two.txt"), "Alpha\ndelta alpha\n");
        File.WriteAllText(Path.Combine(notes, "three.md"), "nothing here\nbeta only\n");
        File.WriteAllText(Path.Combine(notes, "spans.txt"), "begin\nA\nB\nend\n");
        byte[] binary = "alpha\0binary"u8.ToArray();
        byte[] invalid = [0x61, 0xFF, 0x0A];
        File.WriteAllBytes(Path.Combine(source, "binary.bin"), binary);
        File.WriteAllBytes(Path.Combine(source, "invalid.dat"), invalid);
        File.WriteAllText(Path.Combine(source, "large.txt"), new string('x', 200) + "\nalpha\n");
        using var view = OpenTree(root, source);
        string one = Path.Combine("notes", "one.txt"), two = Path.Combine("notes", "two.txt"), three = Path.Combine("notes", "three.md");
        string spans = Path.Combine("notes", "spans.txt");

        var literal = view.Grep(new WorkspaceGrepRequest { Pattern = "alpha", Include = ["notes/**"] });
        Require(literal.Hits.Count == 3 && literal.Next == null && literal.HasMore == false &&
            literal.Stats is { FilesScanned: 4, FilesMatched: 2, Hits: 3, SkippedLinks: 0, SkippedTooLarge: 0, SkippedBinary: 0,
                SkippedInvalidUtf8: 0, SkippedReadErrors: 0, Timeouts: 0, BudgetExhausted: false, HitLimitReached: false } &&
            literal.Stats.SkippedFiles == 0 && literal.Stats.BytesScanned > 0,
            "literal grep reports every matching line and its statistics");
        Require(literal.Hits[0].Path == one && literal.Hits[0] is { Line: 1, Column: 1, EndLine: 1, EndColumn: 6, Text: "alpha", LineText: "alpha" } &&
            literal.Hits[0].Before.Count == 0 && literal.Hits[0].After.Count == 0 &&
            literal.Hits[1] is { Path: var secondPath, Line: 4, Column: 1, EndLine: 4, EndColumn: 6, LineText: "alpha again" } &&
            secondPath == one && literal.Hits[2] is { Line: 2, Column: 7, EndLine: 2, EndColumn: 12, Text: "alpha", LineText: "delta alpha" } &&
            literal.Hits[2].Path == two, "hits report one-based lines, UTF-16 columns and line text");

        var context = view.Grep(new WorkspaceGrepRequest { Pattern = "beta", Include = ["notes/**"], Before = 1, After = 1 });
        Require(context.Hits.Count == 2 && context.Hits[0].Path == one && context.Hits[0] is { Line: 2, Column: 1, Text: "beta", LineText: "beta" } &&
            context.Hits[0].Before.Single() == new WorkspaceTextLine(1, "alpha") &&
            context.Hits[0].After.Single() == new WorkspaceTextLine(3, "gamma") &&
            context.Hits[1].Path == three && context.Hits[1] is { Line: 2, Column: 1, LineText: "beta only" } &&
            context.Hits[1].Before.Single() == new WorkspaceTextLine(1, "nothing here") && context.Hits[1].After.Count == 0,
            "context lines surround each hit");

        var folded = view.Grep(new WorkspaceGrepRequest { Pattern = "ALPHA", IgnoreCase = true, Include = ["notes/**"] });
        Require(folded.Hits.Count == 4 && folded.Hits[2] is { Path: var thirdPath, Line: 1, Column: 1, EndColumn: 6, Text: "Alpha" } &&
            thirdPath == two && folded.Hits[3] is { Path: var fourthPath, Line: 2, Column: 7, EndColumn: 12, Text: "alpha" } &&
            fourthPath == two, "ignoreCase matches both spellings");

        var regex = view.Grep(new WorkspaceGrepRequest { Pattern = @"^bet\w*$", Regex = true, Include = ["notes/**"] });
        Require(regex.Hits.Count == 1 && regex.Hits[0].Path == one &&
            regex.Hits[0] is { Line: 2, Column: 1, EndLine: 2, EndColumn: 5, Text: "beta", LineText: "beta" },
            "regular expressions match within each line");

        var across = view.Grep(new WorkspaceGrepRequest
        {
            Pattern = "A.B", Regex = true, Multiline = true, Before = 1, After = 1, Include = ["notes/spans.txt"]
        });
        Require(across.Hits.Count == 1 && across.Hits[0].Path == spans &&
            across.Hits[0] is { Line: 2, Column: 1, EndLine: 3, EndColumn: 2, Text: "A\nB", LineText: "A" } &&
            across.Hits[0].Before.Single() == new WorkspaceTextLine(1, "begin") &&
            across.Hits[0].After.Single() == new WorkspaceTextLine(4, "end"), "multiline regex matches span line breaks");
        var literalSpan = view.Grep(new WorkspaceGrepRequest { Pattern = "A\nB", Multiline = true, Include = ["notes/spans.txt"] });
        Require(literalSpan.Hits.Count == 1 && literalSpan.Hits[0] is { Line: 2, Column: 1, EndLine: 3, EndColumn: 2, Text: "A\nB" },
            "literal multiline searches cross line breaks");
        Throws<ArgumentException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "A\nB", Include = ["notes/**"] }),
            "single-line literal patterns reject line breaks");
        Throws<ArgumentException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "" }), "empty patterns");
        Throws<ArgumentException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "(", Regex = true }), "invalid expressions");
        Throws<ArgumentOutOfRangeException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "a", MaxMatches = 0 }),
            "hit limits must be positive");
        Throws<ArgumentOutOfRangeException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "a", MaxFileBytes = -1 }),
            "file limits must not be negative");

        var skipped = view.Grep(new WorkspaceGrepRequest { Pattern = "alpha", MaxFileBytes = 100 });
        long expectedBytes = new[] { "binary.bin", "invalid.dat", Path.Combine("notes", "one.txt"), Path.Combine("notes", "spans.txt"),
            Path.Combine("notes", "three.md"), Path.Combine("notes", "two.txt") }.Sum(path => new FileInfo(Path.Combine(source, path)).Length);
        Require(skipped.Hits.Count == 3 && skipped.Stats is { FilesScanned: 6, FilesMatched: 2, SkippedTooLarge: 1, SkippedBinary: 1,
                SkippedInvalidUtf8: 1, SkippedLinks: 0, SkippedReadErrors: 0, Timeouts: 0 } &&
            skipped.Stats.BytesScanned == expectedBytes && skipped.Stats.SkippedFiles == 3,
            "binary, invalid and oversized files are skipped and counted");
        var filtered = view.Grep(new WorkspaceGrepRequest { Pattern = "alpha", Include = ["notes/one.txt", "notes/two.txt"] });
        Require(filtered.Hits.Count == 3 && filtered.Stats is { FilesScanned: 2, FilesMatched: 2 }, "include rules limit the search");
        var excluded = view.Grep(new WorkspaceGrepRequest { Pattern = "alpha", Include = ["notes/**"], Exclude = ["notes/two.txt"] });
        Require(excluded.Hits.Count == 2 && excluded.Stats is { FilesScanned: 3, FilesMatched: 1 }, "exclude rules remove matches");
    }

    private static void Timeout(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "slow.txt"), new string('a', 40) + "!");
        File.WriteAllText(Path.Combine(source, "calm.txt"), "nothing\n");
        using var view = OpenTree(root, source);
        var result = view.Grep(new WorkspaceGrepRequest
        {
            Pattern = "(a+)+$", Regex = true, RegexTimeout = TimeSpan.FromMilliseconds(50)
        });
        Require(result.Hits.Count == 0 && result.Next == null && result.Stats.Timeouts == 1 &&
            result.Stats is { FilesScanned: 2, FilesMatched: 0, HitLimitReached: false },
            "a regular expression timeout abandons the file and is counted");
        Throws<ArgumentOutOfRangeException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "a", RegexTimeout = TimeSpan.Zero }),
            "zero regular expression timeouts");
        Throws<ArgumentOutOfRangeException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "a", RegexTimeout = TimeSpan.FromDays(30) }),
            "unbounded regular expression timeouts");
    }

    private static void Resume(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var builder = new StringBuilder();
        for (int i = 0; i < 12; i++) builder.Append("hit-").Append(i.ToString("00")).Append('\n');
        File.WriteAllText(Path.Combine(source, "a.txt"), builder.ToString());
        for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(source, $"b{i}.txt"), $"alpha {i}\n" + new string('z', 300) + "\n");
        File.WriteAllText(Path.Combine(source, "multi.txt"), "hit0\nX\nhit1\nX\nhit2\nX\n");
        using var view = OpenTree(root, source);

        var request = new WorkspaceGrepRequest { Pattern = "hit-", MaxMatches = 5 };
        var page = view.Grep(request);
        Require(page.Hits.Count == 5 && page.Stats is { FilesScanned: 1, FilesMatched: 1, HitLimitReached: true, BudgetExhausted: false } &&
            page.Next is { After: "a.txt", Line: 6 } && page.Next.Request == request,
            "a hit limit stops inside a file and returns a cursor");
        var collected = new List<WorkspaceGrepHit>(page.Hits);
        int pages = 1;
        while (page.Next != null)
        {
            page = view.Grep(page.Next);
            collected.AddRange(page.Hits);
            pages++;
        }
        Require(pages == 3 && collected.Count == 12 && collected.Select(hit => hit.Line).SequenceEqual(Enumerable.Range(1, 12)) &&
            collected.All(hit => hit.Path == "a.txt" && hit.Column == 1 && hit.Text == "hit-") && page.Next == null,
            "hit-limit pages resume without gaps or duplicates");
        var stale = view.Grep(new WorkspaceGrepRequest { Pattern = "hit-", MaxMatches = 2 });
        Require(stale.Next != null, "a stale grep cursor is available");
        Throws<ArgumentException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "hit-", MaxMatches = 3 }, stale.Next!),
            "grep cursors bind the hit limit");
        Throws<ArgumentException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "alpha", MaxMatches = 2 }, stale.Next!),
            "grep cursors bind the pattern");

        long fileBytes = new FileInfo(Path.Combine(source, "b0.txt")).Length;
        var budget = new WorkspaceGrepRequest { Pattern = "alpha", Include = ["b*.txt"], MaxBytesScanned = fileBytes + 10 };
        var budgetPage = view.Grep(budget);
        Require(budgetPage.Hits.Count == 1 && budgetPage.Hits[0].Path == "b0.txt" &&
            budgetPage.Stats is { FilesScanned: 1, FilesMatched: 1, BudgetExhausted: true, HitLimitReached: false } &&
            budgetPage.Next is { After: "b1.txt", Line: 1 }, "the byte budget stops at a file boundary");
        var budgetHits = new List<WorkspaceGrepHit>(budgetPage.Hits);
        int budgetPages = 1;
        while (budgetPage.Next != null)
        {
            budgetPage = view.Grep(budgetPage.Next);
            budgetHits.AddRange(budgetPage.Hits);
            budgetPages++;
        }
        Require(budgetPages == 4 && budgetHits.Select(hit => hit.Path).SequenceEqual(["b0.txt", "b1.txt", "b2.txt", "b3.txt"]) &&
            budgetHits.All(hit => hit.Line == 1 && hit.Column == 1), "budget pages visit every file exactly once");

        var multiRequest = new WorkspaceGrepRequest
        {
            Pattern = @"hit\d", Regex = true, Multiline = true, MaxMatches = 1, Include = ["multi.txt"]
        };
        var multi = view.Grep(multiRequest);
        Require(multi.Hits.Count == 1 && multi.Hits[0] is { Path: "multi.txt", Line: 1, Column: 1, EndLine: 1, EndColumn: 5, Text: "hit0" } &&
            multi.Next is { After: "multi.txt", Line: 3 }, "multiline hit limits resume at the next start line");
        var multiLines = new List<int> { multi.Hits[0].Line };
        while (multi.Next != null)
        {
            multi = view.Grep(multi.Next);
            multiLines.AddRange(multi.Hits.Select(hit => hit.Line));
        }
        Require(multi.Next == null && multiLines.SequenceEqual([1, 3, 5]), "multiline pages resume without gaps or duplicates");

        using (var batch = view.BeginChanges())
        {
            batch.Write("b0.txt", "changed"u8);
            Require(batch.Commit().Published, "publish a change");
        }
        Throws<InvalidOperationException>(() => view.Grep(stale.Next!), "grep cursors are bound to one generation");
    }

    private static void LinkGuards(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "data.txt"), "seed alpha\n");
        try { File.CreateSymbolicLink(Path.Combine(source, "alias.txt"), "data.txt"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine("SKIP workspace queries: link guards " + e.Message);
            return;
        }
        using var view = OpenTree(root, source);
        var hidden = view.GlobPage(new WorkspaceGlobRequest { Include = ["**"] });
        Require(hidden.Entries.All(entry => entry.RelativePath != "alias.txt") && hidden.TotalMatches == 1,
            "glob hides links unless requested");
        var links = view.GlobPage(new WorkspaceGlobRequest { Include = ["alias.txt"], Files = false, Links = true });
        Require(links.TotalMatches == 1 && links.Entries.Single().Kind == EntryKind.FileLink, "glob reports links as metadata");
        Throws<InvalidOperationException>(() => view.ReadBytes("alias.txt"), "byte reads refuse link entries");
        Throws<InvalidOperationException>(() => view.ReadLines("alias.txt"), "line reads refuse link entries");
        var search = view.Grep(new WorkspaceGrepRequest { Pattern = "alpha" });
        Require(search.Hits.Count == 1 && search.Hits[0].Path == "data.txt" && search.Hits[0] is { Line: 1, Column: 6 } &&
            search.Stats is { FilesScanned: 1, FilesMatched: 1, SkippedLinks: 1 }, "grep skips link entries and counts them");
    }

    private static void Integrity(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha\n");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        using var view = store.OpenLogicalWorkspace("main");
        Require(view.Grep(new WorkspaceGrepRequest { Pattern = "alpha" }).Hits.Count == 1 && view.ReadBytes("a.txt").AtEnd,
            "one pinned snapshot serves every file of a page");
        Damage(store, seed, "a.txt", payload =>
        {
            using var file = File.OpenWrite(payload);
            file.WriteByte((byte)'A');
        });
        Throws<InvalidDataException>(() => view.Grep(new WorkspaceGrepRequest { Pattern = "alpha" }),
            "a damaged payload fails the stored digest check");
        Require(view.ReadBytes("a.txt").Data[0] == (byte)'A', "a same-length edit keeps streamed reads available");
        Damage(store, seed, "b.txt", payload =>
        {
            using var file = new FileStream(payload, FileMode.Append, FileAccess.Write);
            file.WriteByte((byte)'!');
        });
        Throws<InvalidDataException>(() => view.ReadBytes("b.txt"), "stored payload length mismatch on byte reads");
        Throws<InvalidDataException>(() => view.ReadLines("b.txt"), "stored payload length mismatch on line reads");
    }

    private static void Damage(SnapshotStore store, GenerationId seed, string path, Action<string> damage)
    {
        string payload = Path.Combine(store.Root, "generations", seed.Value, "files", path);
        var flags = File.GetAttributes(payload);
        File.SetAttributes(payload, flags & ~FileAttributes.ReadOnly);
        try { damage(payload); }
        finally { File.SetAttributes(payload, flags); }
    }

    private static void Live(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "first\nsecond\nthird\n");
        File.WriteAllText(Path.Combine(source, "b.txt"), "beta first\n");
        Directory.CreateDirectory(Path.Combine(source, "docs"));
        File.WriteAllText(Path.Combine(source, "docs", "c.txt"), "gamma\n");
        using var view = OpenTree(root, source);
        var logicalCursor = view.GlobPage(new WorkspaceGlobRequest { Include = ["**"], PageSize = 1 });
        Require(logicalCursor.Next != null && logicalCursor.Snapshot.Source == WorkspaceQuerySource.Logical && !logicalCursor.Snapshot.IsLive,
            "logical glob pages produce a cursor");
        string execution = view.GetExecutionRoot(Path.Combine(root, "work"));
        Require(view.ExecutionRoot == execution && view.Snapshot() is { Source: WorkspaceQuerySource.Execution, IsLive: true } live &&
            live.Generation == view.Head && live.Branch == "main", "queries report the live execution source");
        Throws<InvalidOperationException>(() => view.GlobPage(logicalCursor.Next!), "cursors do not mix logical and live observations");

        File.WriteAllText(Path.Combine(execution, "a.txt"), "live\nsecond\nchanged\n");
        var range = view.ReadBytes("a.txt", 0, 4);
        Require(range.Snapshot.Source == WorkspaceQuerySource.Execution && range.Data.SequenceEqual("live"u8.ToArray()) &&
            range.TotalLength == 20 && !range.AtEnd, "live byte reads serve the execution directory");
        var page = view.ReadLines("a.txt", 1, 2, 1 << 20);
        Require(page.Lines.Select(line => line.Text).SequenceEqual(["live", "second"]) && page.Next != null &&
            page.Snapshot.Source == WorkspaceQuerySource.Execution, "live line pages read the execution file");
        var glob = view.GlobPage(new WorkspaceGlobRequest { Include = ["**"], PageSize = 1 });
        Require(glob.Entries.Count == 1 && glob.Next != null && glob.Snapshot.Source == WorkspaceQuerySource.Execution,
            "live glob pages produce a cursor");
        var search = view.Grep(new WorkspaceGrepRequest { Pattern = "e", MaxMatches = 1 });
        Require(search.Hits.Count == 1 && search.Hits[0].Path == "a.txt" && search.Hits[0].Line == 1 && search.Next != null,
            "live grep pages produce a cursor");
        var liveLines = new List<string>(page.Lines.Select(line => line.Text));
        WorkspaceLinePage lineWalk = page;
        while (lineWalk.Next != null)
        {
            lineWalk = view.ReadLines(lineWalk.Next);
            liveLines.AddRange(lineWalk.Lines.Select(line => line.Text));
        }
        Require(liveLines.SequenceEqual(["live", "second", "changed"]) && lineWalk.Next == null,
            "live line continuation succeeds while the file is unchanged");
        var liveEntries = new List<string>(glob.Entries.Select(entry => entry.RelativePath));
        WorkspaceGlobPage globWalk = glob;
        while (globWalk.Next != null)
        {
            globWalk = view.GlobPage(globWalk.Next);
            liveEntries.AddRange(globWalk.Entries.Select(entry => entry.RelativePath));
        }
        Require(liveEntries.SequenceEqual(["a.txt", "b.txt", Path.Combine("docs", "c.txt")]) && globWalk.Next == null &&
            globWalk.TotalMatches == 3, "live glob continuation succeeds while the directory is unchanged");
        var liveHits = new List<string>(search.Hits.Select(hit => hit.Path + ":" + hit.Line));
        WorkspaceGrepPage grepWalk = search;
        while (grepWalk.Next != null)
        {
            grepWalk = view.Grep(grepWalk.Next);
            liveHits.AddRange(grepWalk.Hits.Select(hit => hit.Path + ":" + hit.Line));
        }
        Require(grepWalk.Next == null && liveHits.SequenceEqual(["a.txt:1", "a.txt:2", "a.txt:3", "b.txt:1"]),
            "live grep continuation succeeds while the directory is unchanged");

        File.WriteAllText(Path.Combine(execution, "extra.txt"), "added\n");
        Throws<InvalidOperationException>(() => view.GlobPage(glob.Next!), "live glob continuation refuses changed contents");
        Throws<InvalidOperationException>(() => view.ReadLines(page.Next!), "live line continuation refuses changed contents");
        Throws<InvalidOperationException>(() => view.Grep(search.Next!), "live grep continuation refuses changed contents");
        var current = view.Grep(new WorkspaceGrepRequest { Pattern = "added" });
        Require(current.Hits.Count == 1 && current.Hits[0].Path == "extra.txt" && current.Hits[0] is { Line: 1, Column: 1 },
            "live reads observe added files");

        string outside = Path.Combine(root, "outside.txt");
        File.WriteAllText(outside, "secret\n");
        bool linked = false;
        try { File.CreateSymbolicLink(Path.Combine(execution, "escape.txt"), outside); linked = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine("SKIP workspace queries: live links " + e.Message);
        }
        if (linked)
        {
            var links = view.GlobPage(new WorkspaceGlobRequest { Include = ["escape.txt"], Files = false, Links = true });
            Require(links.TotalMatches == 1 && links.Entries.Single().Kind == EntryKind.FileLink, "live manifests expose links as metadata");
            Throws<InvalidOperationException>(() => view.ReadBytes("escape.txt"), "live byte reads refuse link escapes");
            Throws<InvalidOperationException>(() => view.ReadLines("escape.txt"), "live line reads refuse link escapes");
            var escape = view.Grep(new WorkspaceGrepRequest { Pattern = "secret", Include = ["escape.txt"] });
            Require(escape.Hits.Count == 0 && escape.Stats is { FilesScanned: 0, SkippedLinks: 1 },
                "live grep skips link escapes and counts them");
        }

        view.DiscardExecution();
        Require(view.ExecutionRoot == null && view.Snapshot().Source == WorkspaceQuerySource.Logical,
            "discarding restores logical queries");
        Throws<InvalidOperationException>(() => view.Grep(search.Next!), "cursors do not mix live and logical observations");
        var logical = view.Grep(new WorkspaceGrepRequest { Pattern = "first" });
        Require(logical.Hits.Count == 2 && logical.Hits.All(hit => hit.Path is "a.txt" or "b.txt"),
            "logical queries resume after discarding the execution directory");
    }
}
