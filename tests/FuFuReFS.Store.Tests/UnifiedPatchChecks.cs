using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Strict unified patch regressions: multi-file parsing, path traversal and unsupported syntax
/// rejection, exact context/head validation, preview without mutation, atomic ChangeSet apply with
/// stale-head CAS, newline/BOM/no-trailing-newline handling, empty/added/deleted files, limits, policy
/// rejections and export/apply round trips. The caller owns and deletes <c>root</c>, which must not exist yet.
/// </summary>
internal static class UnifiedPatchChecks
{
    public static void Run(string root, bool refs = false)
    {
        _ = refs;
        string basis = Directory.CreateDirectory(root).FullName;
        Console.WriteLine("INFO unified patch checks");
        ParseChecks(Path.Combine(basis, "parse"));
        ApplyChecks(Path.Combine(basis, "apply"));
        RejectionChecks(Path.Combine(basis, "rejections"));
        StaleAndLimitChecks(Path.Combine(basis, "stale"));
        ExportChecks(Path.Combine(basis, "export"));
    }

    // --------------------------------------------------------------------------------------------- parse
    private static void ParseChecks(string root)
    {
        Directory.CreateDirectory(root);
        Check(UnifiedPatch.Parse("").IsEmpty, "empty patch parses as an empty document");
        Check(UnifiedPatch.Parse(Encoding.UTF8.GetBytes(string.Empty)).IsEmpty, "empty byte patch parses as an empty document");

        const string multi = """
            --- a/a.txt
            +++ b/a.txt
            @@ -1,2 +1,2 @@
             alpha
            -beta
            +BETA
            --- /dev/null
            +++ b/dir with space/new file.txt
            @@ -0,0 +1 @@
            +hello
            \ No newline at end of file
            --- a/gone.txt
            +++ /dev/null
            @@ -1 +0,0 @@
            -bye
            """;
        var parsed = UnifiedPatch.Parse(multi);
        Check(parsed.Files.Count == 3 && parsed.Files.Select(f => f.Action).SequenceEqual(new[]
            { UnifiedPatchAction.Modify, UnifiedPatchAction.Create, UnifiedPatchAction.Delete }),
            "multi-file patch derives modify, create and delete actions from /dev/null headers");
        var modify = parsed.Files[0];
        Check(modify.Path == "a.txt" && modify.Hunks.Count == 1 && modify.Hunks[0].OldStart == 1 &&
            modify.Hunks[0].OldCount == 2 && modify.Hunks[0].NewStart == 1 && modify.Hunks[0].NewCount == 2 &&
            modify.Hunks[0].Lines.Select(l => l.Kind).SequenceEqual(new[]
                { UnifiedPatchLineKind.Context, UnifiedPatchLineKind.Remove, UnifiedPatchLineKind.Add }) &&
            modify.Hunks[0].Lines[0].Text == "alpha" && modify.Hunks[0].Lines[1].Text == "beta" &&
            modify.Hunks[0].Lines[2].Text == "BETA",
            "hunk header ranges and line kinds parse exactly");
        var create = parsed.Files[1];
        Check(create.Path == Path.Combine("dir with space", "new file.txt") && create.Hunks.Count == 1 &&
            create.Hunks[0].OldStart == 0 && create.Hunks[0].OldCount == 0 && create.Hunks[0].NewStart == 1 &&
            create.Hunks[0].NewCount == 1 && create.Hunks[0].Lines[0].Kind == UnifiedPatchLineKind.Add &&
            create.Hunks[0].Lines[0].Text == "hello" && create.Hunks[0].Lines[0].NoNewline,
            "create section keeps spaces, zero old range and the no-newline marker");
        Check(parsed.Files[2].Path == "gone.txt" && parsed.Files[2].Hunks[0].NewStart == 0 &&
            parsed.Files[2].Hunks[0].NewCount == 0 && parsed.Files[2].Hunks[0].Lines[0].Kind == UnifiedPatchLineKind.Remove,
            "delete section parses its zero new range");

        string bomCrlf = "\uFEFF--- a/x\r\n+++ b/x\r\n@@ -1 +1 @@\r\n-old\r\n+new\r\n";
        foreach (var bytesDoc in new[]
                 {
                     UnifiedPatch.Parse(Encoding.UTF8.GetBytes(bomCrlf)),
                     UnifiedPatch.Parse(new MemoryStream(Encoding.UTF8.GetBytes(bomCrlf)))
                 })
        {
            Check(bytesDoc.Files.Count == 1 && bytesDoc.Files[0].Hunks[0].Lines.Count == 2 &&
                bytesDoc.Files[0].Hunks[0].Lines.All(l => !l.Text.Contains('\r')),
                "UTF-8 BOM and CRLF transport are normalized without leaving carriage returns in text");
        }
        var targetBom = UnifiedPatch.Parse("--- a/bom.txt\n+++ b/bom.txt\n@@ -1,2 +1,2 @@\n \uFEFFfirst\n-second\n+SECOND\n");
        Check(targetBom.Files[0].Hunks[0].Lines[0].Text == "\uFEFFfirst" && !targetBom.Files[0].Hunks[0].Lines[1].NoNewline,
            "a BOM inside hunk text remains ordinary target content");
        var headersOnly = UnifiedPatch.Parse("--- /dev/null\n+++ b/empty\n--- a/gone\n+++ /dev/null\n");
        Check(headersOnly.Files.Count == 2 && headersOnly.Files[0].Action == UnifiedPatchAction.Create &&
            headersOnly.Files[0].Hunks.Count == 0 && headersOnly.Files[1].Action == UnifiedPatchAction.Delete &&
            headersOnly.Files[1].Hunks.Count == 0, "headers-only create/delete sections represent empty files");
        var insertion = UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1,0 +2 @@\n+inserted\n");
        Check(insertion.Files[0].Hunks[0] is { OldStart: 1, OldCount: 0, NewStart: 2, NewCount: 1 },
            "zero-count ranges and omitted single counts parse");
        var newlineState = UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n\\ No newline at end of file\n");
        Check(newlineState.Files[0].Hunks[0].Lines[1].NoNewline && !newlineState.Files[0].Hunks[0].Lines[0].NoNewline,
            "a trailing no-newline marker attaches only to its preceding added line");
        var explicitSingle = UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1,1 +1,1 @@\n-a\n+b\n");
        Check(explicitSingle.Files[0].Hunks[0] is { OldCount: 1, NewCount: 1 }, "explicit single counts parse like omitted counts");

        Reject<ArgumentException>("traversal path .. is rejected",
            () => UnifiedPatch.Parse("--- a/../escape\n+++ b/../escape\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("nested traversal path is rejected",
            () => UnifiedPatch.Parse("--- a/dir/../../x\n+++ b/dir/../../x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("empty path component is rejected",
            () => UnifiedPatch.Parse("--- a//x\n+++ b//x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("dot path component is rejected",
            () => UnifiedPatch.Parse("--- a/./x\n+++ b/./x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("backslash path is rejected",
            () => UnifiedPatch.Parse("--- a/dir\\x\n+++ b/dir\\x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("drive-like path is rejected",
            () => UnifiedPatch.Parse("--- a/C:/x\n+++ b/C:/x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<ArgumentException>("trailing path whitespace is rejected",
            () => UnifiedPatch.Parse("--- a/x \n+++ b/x \n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<NotSupportedException>("absolute root path header is rejected",
            () => UnifiedPatch.Parse("--- /etc/passwd\n+++ b/etc/passwd\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<NotSupportedException>("missing a/ b/ prefixes are rejected",
            () => UnifiedPatch.Parse("--- x/y\n+++ b/y\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<NotSupportedException>("rename headers are rejected as unsupported",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/y\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<NotSupportedException>("git binary patch syntax is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\nGIT binary patch\nliteral 1\n"));
        Reject<NotSupportedException>("binary-files notice is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\nBinary files a/x and b/x differ\n"));
        Reject<NotSupportedException>("git diff metadata is rejected",
            () => UnifiedPatch.Parse("diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<NotSupportedException>("mode change metadata is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\nold mode 100644\nnew mode 100755\n"));
        Reject<NotSupportedException>("rename metadata is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\nrename from x\nrename to y\n"));
        Reject<NotSupportedException>("combined diff hunks are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@@ -1,2 -1,2 +1,2 @@@\n  a\n"));
        Reject<NotSupportedException>("hunk section headings are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@ function\n-a\n+b\n"));
        Reject<NotSupportedException>("unknown patch markers are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n\\ No newline at end of file?\n"));
        Reject<InvalidDataException>("missing +++ header is rejected",
            () => UnifiedPatch.Parse("--- a/x\n"));
        Reject<InvalidDataException>("both sides /dev/null is rejected",
            () => UnifiedPatch.Parse("--- /dev/null\n+++ /dev/null\n"));
        Reject<InvalidDataException>("modify section without hunks is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n"));
        Reject<InvalidDataException>("duplicate file sections are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<InvalidDataException>("empty hunks are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -0,0 +0,0 @@\n"));
        Reject<InvalidDataException>("hunk line count mismatch is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1,2 +1 @@\n-a\n+b\n"));
        Reject<InvalidDataException>("extra hunk lines after declared counts are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n+extra\n"));
        Reject<InvalidDataException>("blank line outside a hunk is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n\n"));
        Reject<InvalidDataException>("create section with context lines is rejected",
            () => UnifiedPatch.Parse("--- /dev/null\n+++ b/x\n@@ -1 +1 @@\n a\n"));
        Reject<InvalidDataException>("delete section with added lines is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ /dev/null\n@@ -1 +1 @@\n-a\n+b\n"));
        Reject<InvalidDataException>("overlapping hunks are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n a\n-b\n+B\n@@ -2 +2 @@\n-b\n+B\n"));
        Reject<InvalidDataException>("old-side lines after a no-newline marker are rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n-a\n\\ No newline at end of file\n-b\n+c\n+d\n"));
        Reject<InvalidDataException>("marker without a preceding hunk line is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n\\ No newline at end of file\n"));
        Reject<InvalidDataException>("invalid hunk line prefix is rejected",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\nx\n"));
        Reject<InvalidDataException>("invalid UTF-8 patch bytes are rejected",
            () => UnifiedPatch.Parse(new byte[] { 0xFF, 0xFE }));
        Reject<InvalidDataException>("NUL patch bytes are rejected",
            () => UnifiedPatch.Parse(new byte[] { (byte)'-', 0, (byte)'\n' }));
        Reject<NotSupportedException>("MaxBytes rejects oversized string patches",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n", new() { MaxBytes = 8 }));
        Reject<NotSupportedException>("MaxBytes rejects oversized byte patches",
            () => UnifiedPatch.Parse(Encoding.UTF8.GetBytes("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n"), new() { MaxBytes = 8 }));
        Reject<NotSupportedException>("MaxBytes rejects oversized stream patches",
            () => UnifiedPatch.Parse(new MemoryStream(Encoding.UTF8.GetBytes("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n")), new() { MaxBytes = 8 }));
        Reject<NotSupportedException>("MaxFiles rejects excessive sections",
            () => UnifiedPatch.Parse("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-a\n+b\n--- a/y\n+++ b/y\n@@ -1 +1 @@\n-a\n+b\n", new() { MaxFiles = 1 }));
    }

    // --------------------------------------------------------------------------------------------- apply
    private static void ApplyChecks(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        WriteBytes(source, "a.txt", "alpha\nbeta\ngamma\n");
        WriteBytes(source, "crlf.txt", "one\r\ntwo\r\n");
        WriteBytes(source, "bom.txt", "\uFEFFfirst\nsecond\n");
        WriteBytes(source, "nonl.txt", "line");
        WriteBytes(source, "empty.txt", "");
        WriteBytes(source, "remove.txt", "gone\n");
        WriteBytes(source, "empty-delete.txt", "");
        WriteBytes(source, "two.txt", "a\nb\n");
        WriteBytes(source, "nl.txt", "line\n");
        WriteBytes(Path.Combine(source, "nested"), "keep.txt", "keep\n");

        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        int generations = GenerationCount(store);
        var manifestBefore = store.Manifest(seed);

        const string patch = """
            --- a/a.txt
            +++ b/a.txt
            @@ -1,3 +1,4 @@
             alpha
            -beta
            +BETA
            +extra
             gamma
            --- a/crlf.txt
            +++ b/crlf.txt
            @@ -1,2 +1,3 @@
             one
            -two
            +TWO
            +three
            --- a/bom.txt
            +++ b/bom.txt
            @@ -1,2 +1,2 @@
             ﻿first
            -second
            +SECOND
            --- a/nonl.txt
            +++ b/nonl.txt
            @@ -1 +1 @@
            -line
            \ No newline at end of file
            +line
            --- a/empty.txt
            +++ b/empty.txt
            @@ -0,0 +1,2 @@
            +first
            +second
            --- /dev/null
            +++ b/fresh/deep/new.txt
            @@ -0,0 +1,2 @@
            +hello
            +world
            --- /dev/null
            +++ b/fresh/empty.txt
            --- a/remove.txt
            +++ /dev/null
            @@ -1 +0,0 @@
            -gone
            --- a/empty-delete.txt
            +++ /dev/null
            """;

        var preview = store.PreviewUnifiedPatch("main", seed, patch);
        var expectedFiles = new[]
        {
            "a.txt", "crlf.txt", "bom.txt", "nonl.txt", "empty.txt",
            Path.Combine("fresh", "deep", "new.txt"), Path.Combine("fresh", "empty.txt"),
            "remove.txt", "empty-delete.txt"
        };
        Check(preview.HeadMatches && preview.CanApply && preview.ObservedHead == seed && preview.ExpectedHead == seed &&
            preview.Files.Select(f => f.Path).SequenceEqual(expectedFiles),
            "preview reports every planned file against the expected head in patch order");
        Check(preview.Directories.SequenceEqual(new[] { "fresh", Path.Combine("fresh", "deep") }),
            "preview lists missing directories in parent-first order once");
        var aChange = preview.Files[0];
        Check(aChange is { Action: UnifiedPatchAction.Modify, Existed: true, ContentChanged: true, Hunks: 1, LinesAdded: 2, LinesRemoved: 1 } &&
            aChange.OldLength == Utf8("alpha\nbeta\ngamma\n").Length && aChange.NewLength == Utf8("alpha\nBETA\nextra\ngamma\n").Length &&
            aChange.OldSha256 != null && aChange.NewSha256 != null && aChange.OldSha256 != aChange.NewSha256,
            "preview computes exact lengths, digests and line counts for a modified file");
        var createChange = preview.Files.Single(f => f.Path == Path.Combine("fresh", "empty.txt"));
        Check(createChange is { Action: UnifiedPatchAction.Create, Existed: false, ContentChanged: true, OldLength: 0, NewLength: 0, NewSha256: not null } &&
            preview.Files.Single(f => f.Path == "remove.txt") is { Action: UnifiedPatchAction.Delete, Existed: true, ContentChanged: true, NewSha256: null, NewLength: 0 },
            "preview summarizes empty create and delete sections");
        Check(store.Head("main") == seed && GenerationCount(store) == generations &&
            store.Manifest(seed).GetEntry("fresh") == null && manifestBefore.FileCount == store.Manifest(seed).FileCount,
            "preview neither advances the head nor writes generations or directories");

        var result = store.ApplyUnifiedPatch("main", seed, UnifiedPatch.Parse(patch));
        Check(result.Published && result.Changed && result.Head != seed && store.Head("main") == result.Head &&
            result.Files.Select(f => f.Path).SequenceEqual(expectedFiles) &&
            result.Directories.SequenceEqual(new[] { "fresh", Path.Combine("fresh", "deep") }),
            "apply publishes one new head with all previewed files in one generation");
        ExpectBytes(store, result.Head, "a.txt", Utf8("alpha\nBETA\nextra\ngamma\n"), "modified lines are exact");
        ExpectBytes(store, result.Head, "crlf.txt", Utf8("one\r\nTWO\r\nthree\r\n"),
            "LF patch text preserves CRLF line endings including added lines");
        ExpectBytes(store, result.Head, "bom.txt", Utf8("\uFEFFfirst\nSECOND\n"),
            "target BOM bytes are matched and preserved exactly");
        ExpectBytes(store, result.Head, "nonl.txt", Utf8("line\n"),
            "no-newline old marker plus newline addition produces a trailing newline");
        ExpectBytes(store, result.Head, "empty.txt", Utf8("first\nsecond\n"),
            "modifying an empty file creates its first lines");
        ExpectBytes(store, result.Head, Path.Combine("fresh", "deep", "new.txt"), Utf8("hello\nworld\n"),
            "created file bytes are exact below newly created directories");
        ExpectBytes(store, result.Head, Path.Combine("fresh", "empty.txt"), Array.Empty<byte>(),
            "headers-only create makes an empty regular file");
        ExpectGone(store, result.Head, "remove.txt");
        ExpectGone(store, result.Head, "empty-delete.txt");
        ExpectDirectory(store, result.Head, "fresh");
        ExpectDirectory(store, result.Head, Path.Combine("fresh", "deep"));
        Check(store.Manifest(result.Head).GetEntry(Path.Combine("fresh", "empty.txt")) is { Kind: EntryKind.File, Length: 0 },
            "empty created file exists in the manifest with zero length");

        int afterFirst = GenerationCount(store);
        var noop = store.PreviewUnifiedPatch("main", result.Head,
            "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-alpha\n+alpha\n");
        Check(noop.Files.Single() is { Action: UnifiedPatchAction.Modify, ContentChanged: false, OldSha256: var oldSha, NewSha256: var newSha } &&
            oldSha == newSha, "modify section reproducing identical bytes previews as unchanged");
        var noopResult = store.ApplyUnifiedPatch("main", result.Head,
            "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-alpha\n+alpha\n");
        Check(noopResult.Published && !noopResult.Changed && noopResult.Head == result.Head &&
            GenerationCount(store) == afterFirst,
            "an identical-bytes patch publishes without creating a generation");

        var emptyPreview = store.PreviewUnifiedPatch("main", result.Head, string.Empty);
        var emptyResult = store.ApplyUnifiedPatch("main", result.Head, string.Empty);
        Check(emptyPreview.IsEmpty && emptyPreview.CanApply && emptyResult.Published && !emptyResult.Changed &&
            emptyResult.Head == result.Head && GenerationCount(store) == afterFirst,
            "an empty patch is a strict-head no-op");

        var bomMissing = Capture(() => store.PreviewUnifiedPatch("main", result.Head,
            "--- a/bom.txt\n+++ b/bom.txt\n@@ -1,2 +1,2 @@\n first\n-SECOND\n+THIRD\n"));
        Check(bomMissing is InvalidDataException, "a patch line missing the target BOM does not match");
    }

    // --------------------------------------------------------------------------------------- rejections
    private static void RejectionChecks(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        WriteBytes(source, "a.txt", "alpha\n");
        WriteBytes(source, "two.txt", "a\nb\n");
        WriteBytes(source, "nonl.txt", "line");
        WriteBytes(source, "nl.txt", "line\n");
        WriteBytes(Path.Combine(source, "nested"), "keep.txt", "keep\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        int generations = GenerationCount(store);

        void RejectApply<T>(string label, string patch, UnifiedPatchApplyOptions? options = null) where T : Exception
        {
            var previewError = Capture(() => store.PreviewUnifiedPatch("main", seed, patch, options));
            var applyError = Capture(() => store.ApplyUnifiedPatch("main", seed, patch, options));
            Check(previewError is T && applyError is T && store.Head("main") == seed &&
                GenerationCount(store) == generations && store.Manifest(seed).GetEntry("fresh") == null,
                "patch rejection is atomic for " + label);
        }

        const string atomic =
            """
            --- /dev/null
            +++ b/fresh/fail.txt
            @@ -0,0 +1 @@
            +never
            --- a/two.txt
            +++ b/two.txt
            @@ -1 +1 @@
            -wrong
            +right
            """;
        RejectApply<InvalidDataException>("a later mismatched section after a valid create", atomic);
        Check(ReadBytes(store, seed, "two.txt").SequenceEqual(Utf8("a\nb\n")) &&
            store.Manifest(seed).GetEntry(Path.Combine("fresh", "fail.txt")) == null,
            "a failed multi-file patch leaves no head, file or directory behind");

        RejectApply<InvalidDataException>("a context line at the wrong position",
            "--- a/two.txt\n+++ b/two.txt\n@@ -1 +1 @@\n-b\n+B\n");
        RejectApply<InvalidDataException>("a wrong removed line",
            "--- a/two.txt\n+++ b/two.txt\n@@ -1 +1 @@\n-wrong\n+right\n");
        RejectApply<InvalidDataException>("a hunk beyond end of file",
            "--- a/two.txt\n+++ b/two.txt\n@@ -5 +5 @@\n-x\n+y\n");
        RejectApply<InvalidDataException>("a missing no-newline marker on an unterminated line",
            "--- a/nonl.txt\n+++ b/nonl.txt\n@@ -1 +1 @@\n-line\n+LINE\n");
        RejectApply<InvalidDataException>("a no-newline marker on a terminated line",
            "--- a/nl.txt\n+++ b/nl.txt\n@@ -1 +1 @@\n-line\n\\ No newline at end of file\n+LINE\n");
        RejectApply<InvalidDataException>("a delete hunk that leaves lines behind",
            "--- a/two.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\n");
        RejectApply<InvalidDataException>("creating a file that already exists",
            "--- /dev/null\n+++ b/a.txt\n@@ -0,0 +1 @@\n+x\n");
        RejectApply<InvalidDataException>("modifying an absent file",
            "--- a/absent.txt\n+++ b/absent.txt\n@@ -1 +1 @@\n-a\n+b\n");
        RejectApply<InvalidDataException>("deleting an absent file",
            "--- a/absent.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\n");
        RejectApply<InvalidDataException>("modifying a directory path",
            "--- a/nested\n+++ b/nested\n@@ -1 +1 @@\n-a\n+b\n");
        RejectApply<InvalidDataException>("deleting a directory path",
            "--- a/nested\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\n");
        RejectApply<InvalidDataException>("creating a file below a file ancestor",
            "--- /dev/null\n+++ b/a.txt/child\n@@ -0,0 +1 @@\n+x\n");
        RejectApply<InvalidDataException>("conflicting file target and parent directory paths",
            "--- /dev/null\n+++ b/conflict\n@@ -0,0 +1 @@\n+file\n--- /dev/null\n+++ b/conflict/child\n@@ -0,0 +1 @@\n+child\n");
        RejectApply<DirectoryNotFoundException>("creating a file with missing parents disabled",
            "--- /dev/null\n+++ b/fresh/fail.txt\n@@ -0,0 +1 @@\n+x\n",
            new UnifiedPatchApplyOptions { CreateMissingDirectories = false });
        RejectApply<NotSupportedException>("a target exceeding MaxFileBytes",
            "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-alpha\n+ALPHA\n",
            new UnifiedPatchApplyOptions { MaxFileBytes = 3 });
        RejectApply<NotSupportedException>("a result exceeding MaxLines",
            "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1,3 @@\n-alpha\n+one\n+two\n+three\n",
            new UnifiedPatchApplyOptions { MaxLines = 2 });
        RejectApply<NotSupportedException>("a result exceeding MaxTotalBytes",
            "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-alpha\n+ALPHA\n",
            new UnifiedPatchApplyOptions { MaxTotalBytes = 2 });

        string binarySource = Directory.CreateDirectory(Path.Combine(root, "binary-source")).FullName;
        File.WriteAllBytes(Path.Combine(binarySource, "bin.dat"), new byte[] { 0, 1, 2 });
        File.WriteAllBytes(Path.Combine(binarySource, "bad.txt"), new byte[] { 0xC3, 0x28 });
        var binaryStore = SnapshotStore.Open(Path.Combine(root, "binary-store"));
        var binarySeed = binaryStore.Initialize("main", binarySource);
        Check(Capture(() => binaryStore.PreviewUnifiedPatch("main", binarySeed,
            "--- a/bin.dat\n+++ b/bin.dat\n@@ -1 +1 @@\n-a\n+b\n")) is NotSupportedException,
            "a binary NUL target is rejected");
        Check(Capture(() => binaryStore.PreviewUnifiedPatch("main", binarySeed,
            "--- a/bad.txt\n+++ b/bad.txt\n@@ -1 +1 @@\n-a\n+b\n")) is NotSupportedException,
            "an invalid UTF-8 target is rejected");

        string policySource = Directory.CreateDirectory(Path.Combine(root, "policy-source")).FullName;
        Directory.CreateDirectory(Path.Combine(policySource, "normal"));
        Directory.CreateDirectory(Path.Combine(policySource, "snap"));
        Directory.CreateDirectory(Path.Combine(policySource, "skip"));
        WriteBytes(Path.Combine(policySource, "normal"), "a.txt", "alpha\n");
        WriteBytes(Path.Combine(policySource, "snap"), "note.txt", "note\n");
        WriteBytes(Path.Combine(policySource, "skip"), "old.txt", "old\n");
        static EntryPolicy Policy(string path) =>
            path == "skip" ? EntryPolicy.Exclude : path == "snap" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track;
        var policyStore = SnapshotStore.Open(Path.Combine(root, "policy-store"), new StoreOptions { Policy = Policy });
        var policySeed = policyStore.Initialize("main", policySource);
        Check(Capture(() => policyStore.PreviewUnifiedPatch("main", policySeed,
            "--- a/snap/note.txt\n+++ b/snap/note.txt\n@@ -1 +1 @@\n-note\n+NOTE\n")) is IOException,
            "writing a snapshot-only path is rejected");
        Check(Capture(() => policyStore.PreviewUnifiedPatch("main", policySeed,
            "--- /dev/null\n+++ b/skip/new.txt\n@@ -0,0 +1 @@\n+x\n")) is IOException,
            "creating below an excluded path is rejected");
        Check(Capture(() => policyStore.ExportUnifiedPatch(policySeed, policySeed, Path.Combine("snap", "note.txt"))) is NotSupportedException,
            "explicitly exporting a snapshot-only path is rejected");
        var policyPatch = "--- a/normal/a.txt\n+++ b/normal/a.txt\n@@ -1 +1 @@\n-alpha\n+ALPHA\n";
        var policyResult = policyStore.ApplyUnifiedPatch("main", policySeed, policyPatch);
        Check(policyResult.Published && ReadBytes(policyStore, policyResult.Head, Path.Combine("normal", "a.txt")).SequenceEqual(Utf8("ALPHA\n")),
            "ordinary tracked paths still apply under a path policy");
    }

    // ----------------------------------------------------------------------------------- stale & limits
    private static void StaleAndLimitChecks(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        WriteBytes(source, "a.txt", "alpha\n");
        WriteBytes(source, "other.txt", "other\n");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = store.Initialize("main", source);
        const string patch = "--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-alpha\n+ALPHA\n";

        using (var other = store.BeginChanges("main", seed))
        {
            other.Write("other.txt", Utf8("changed\n"));
            var moved = other.Commit();
            Check(moved.Published && moved.Head != seed, "an unrelated commit moves the branch head");
            var stale = store.ApplyUnifiedPatch("main", seed, patch);
            Check(!stale.Published && !stale.Changed && stale.Head == moved.Head && stale.Files.Count == 0 &&
                stale.Directories.Count == 0 && store.Head("main") == moved.Head &&
                ReadBytes(store, moved.Head, "a.txt").SequenceEqual(Utf8("alpha\n")),
                "a stale expected head returns Published=false without validating, writing or rebasing");
            var stalePreview = store.PreviewUnifiedPatch("main", seed, patch);
            Check(!stalePreview.HeadMatches && !stalePreview.CanApply && stalePreview.ObservedHead == moved.Head &&
                stalePreview.Files.Count == 1 && stalePreview.Files[0].ContentChanged &&
                store.Head("main") == moved.Head,
                "preview still validates against the expected head while reporting a moved observed head");
            var applied = store.ApplyUnifiedPatch("main", moved.Head, patch);
            Check(applied.Published && applied.Changed && applied.Head != moved.Head &&
                ReadBytes(store, applied.Head, "a.txt").SequenceEqual(Utf8("ALPHA\n")) &&
                ReadBytes(store, applied.Head, "other.txt").SequenceEqual(Utf8("changed\n")),
                "the same patch applies once the expected head is current");

            var lost = store.ApplyUnifiedPatch("main", moved.Head, patch);
            Check(!lost.Published && lost.Head == applied.Head && !lost.Changed,
                "a second apply on the consumed expected head loses the strict CAS");
        }

        string exportSource = Directory.CreateDirectory(Path.Combine(root, "export-source")).FullName;
        WriteBytes(exportSource, "text.txt", "a\nb\nc\n");
        var exportStore = SnapshotStore.Open(Path.Combine(root, "export-store"));
        var exportSeed = exportStore.Initialize("main", exportSource);
        using (var changes = exportStore.BeginChanges("main", exportSeed))
        {
            changes.Write("text.txt", Utf8("x\ny\nz\n"));
            var exportTip = changes.Commit();
            Check(exportTip.Published, "export fixture publishes a modified generation");
            Reject<NotSupportedException>("export MaxBytes rejects oversized files",
                () => exportStore.ExportUnifiedPatch(exportSeed, exportTip.Head, new UnifiedPatchExportOptions { MaxBytes = 1 }));
            Reject<NotSupportedException>("export MaxLines rejects oversized files",
                () => exportStore.ExportUnifiedPatch(exportSeed, exportTip.Head, new UnifiedPatchExportOptions { MaxLines = 2 }));
            Reject<NotSupportedException>("export MaxDiffCells rejects expensive comparisons",
                () => exportStore.ExportUnifiedPatch(exportSeed, exportTip.Head, new UnifiedPatchExportOptions { MaxDiffCells = 0 }));
            Reject<FileNotFoundException>("explicit export of an absent path is rejected",
                () => exportStore.ExportUnifiedPatch(exportSeed, exportTip.Head, "absent.txt"));
            Reject<ArgumentException>("export rejects an invalid path selection",
                () => exportStore.ExportUnifiedPatch(exportSeed, exportTip.Head, new UnifiedPatchExportOptions { Paths = new[] { "../escape" } }));
        }

        string binarySource = Directory.CreateDirectory(Path.Combine(root, "binary-source")).FullName;
        WriteBytes(binarySource, "text.txt", "text\n");
        var binaryStore = SnapshotStore.Open(Path.Combine(root, "binary-store"));
        var binarySeed = binaryStore.Initialize("main", binarySource);
        using (var changes = binaryStore.BeginChanges("main", binarySeed))
        {
            changes.Write("bin.dat", new byte[] { 0, 1, 2 });
            var binaryTip = changes.Commit();
            Check(binaryTip.Published, "binary export fixture publishes");
            Reject<NotSupportedException>("export rejects changed binary content",
                () => binaryStore.ExportUnifiedPatch(binarySeed, binaryTip.Head));
        }
    }

    // ------------------------------------------------------------------------------------------ export
    private static void ExportChecks(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "dir with space"));
        WriteBytes(source, "keep.txt", "unchanged\n");
        WriteBytes(source, "mod.txt", "one\ntwo\nthree\nfour\nfive\n");
        WriteBytes(source, "crlf.txt", "a\r\nb\r\nc\r\n");
        WriteBytes(source, "bom.txt", "\uFEFFhead\nbody\n");
        WriteBytes(source, "nonl.txt", "tail");
        WriteBytes(source, "to-nl.txt", "no-newline");
        WriteBytes(source, "from-nl.txt", "with-newline\n");
        WriteBytes(source, "empty-to.txt", "");
        WriteBytes(source, "to-empty.txt", "removed\n");
        WriteBytes(source, "gone.txt", "gone\n");
        WriteBytes(source, "gone-empty.txt", "");
        WriteBytes(Path.Combine(source, "dir with space"), "file name.txt", "first\nsecond\n");

        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var g0 = store.Initialize("main", source);
        GenerationId g1;
        using (var changes = store.BeginChanges("main", g0))
        {
            changes.Write("mod.txt", Utf8("one\nTWO\nthree\nfour\nfive\nsix\n"));
            changes.Write("crlf.txt", Utf8("a\r\nB\r\nc\r\nd\r\n"));
            changes.Write("bom.txt", Utf8("\uFEFFhead\nBODY\n"));
            changes.Write("nonl.txt", Utf8("tail\n"));
            changes.Write("to-nl.txt", Utf8("no-newline\n"));
            changes.Write("from-nl.txt", Utf8("with-newline"));
            changes.Write("empty-to.txt", Utf8("filled\nline\n"));
            changes.Write("to-empty.txt", Utf8(""));
            changes.Delete("gone.txt");
            changes.Delete("gone-empty.txt");
            changes.CreateDirectory("added");
            changes.Write(Path.Combine("added", "new.txt"), Utf8("new\nfile\n"));
            changes.Write(Path.Combine("added", "crlf.txt"), Utf8("x\r\ny\r\n"));
            changes.Write(Path.Combine("added", "empty.txt"), Array.Empty<byte>());
            changes.Write(Path.Combine("added", "mixed.txt"), Utf8("lf\ncrlf\r\nno-nl"));
            var committed = changes.Commit();
            Check(committed.Published && committed.Head != g0, "export fixture publishes its second generation");
            g1 = committed.Head;
        }

        var patch = store.ExportUnifiedPatch(g0, g1);
        var document = UnifiedPatch.Parse(patch);
        string[] changedPaths =
        [
            Path.Combine("added", "crlf.txt"), Path.Combine("added", "empty.txt"),
            Path.Combine("added", "mixed.txt"), Path.Combine("added", "new.txt"),
            "bom.txt", "crlf.txt", "empty-to.txt", "from-nl.txt", "gone-empty.txt", "gone.txt",
            "mod.txt", "nonl.txt", "to-empty.txt", "to-nl.txt"
        ];
        Check(document.Files.Select(f => f.Path).SequenceEqual(changedPaths),
            "export lists every changed tracked file in ordinal path order and omits unchanged files");
        Check(patch.Contains("--- a/mod.txt", StringComparison.Ordinal) &&
            patch.Contains("+++ b/mod.txt", StringComparison.Ordinal) &&
            patch.Contains("--- /dev/null", StringComparison.Ordinal) &&
            patch.Contains("+++ b/added/new.txt", StringComparison.Ordinal) &&
            patch.Contains("--- a/gone.txt", StringComparison.Ordinal) &&
            patch.Contains("+++ /dev/null", StringComparison.Ordinal) &&
            !patch.Contains("keep.txt", StringComparison.Ordinal) &&
            !patch.Contains("dir with space", StringComparison.Ordinal),
            "export emits a/ and b/ headers, /dev/null sides and skips the unchanged tree");
        Check(patch.Contains("\\ No newline at end of file", StringComparison.Ordinal) &&
            patch.Contains("\uFEFFhead", StringComparison.Ordinal) &&
            document.Files.Single(f => f.Path == Path.Combine("added", "empty.txt")).Action == UnifiedPatchAction.Create &&
            document.Files.Single(f => f.Path == Path.Combine("added", "empty.txt")).Hunks.Count == 0 &&
            document.Files.Single(f => f.Path == "gone-empty.txt") is { Action: UnifiedPatchAction.Delete, Hunks.Count: 0 },
            "export keeps BOM content, no-newline markers and headers-only empty create/delete sections");

        store.CreateBranch("roundtrip", g0);
        var applied = store.ApplyUnifiedPatch("roundtrip", g0, document);
        Check(applied.Published && applied.Changed && applied.Head != g0,
            "the exported patch applies atomically to the earlier generation");
        ExpectSameTree(store, g1, applied.Head, "export then apply round-trips every byte and path exactly");
        ExpectBytes(store, applied.Head, "crlf.txt", Utf8("a\r\nB\r\nc\r\nd\r\n"), "round-trip keeps CRLF exactly");
        ExpectBytes(store, applied.Head, Path.Combine("added", "mixed.txt"), Utf8("lf\ncrlf\r\nno-nl"),
            "round-trip keeps a new file's mixed terminators and missing trailing newline");
        ExpectGone(store, applied.Head, "gone.txt");
        ExpectGone(store, applied.Head, "gone-empty.txt");

        Check(store.ExportUnifiedPatch(g1, g1) == string.Empty, "exporting identical generations returns an empty patch");
        var empty = store.ApplyUnifiedPatch("roundtrip", applied.Head, string.Empty);
        Check(empty.Published && !empty.Changed && empty.Head == applied.Head &&
            store.Manifest(applied.Head).Entries.Count == store.Manifest(g1).Entries.Count,
            "the empty export applies as a strict-head no-op");

        var compactPatch = store.ExportUnifiedPatch(g0, g1, new UnifiedPatchExportOptions { ContextLines = 0 });
        var compactDocument = UnifiedPatch.Parse(compactPatch);
        Check(compactDocument.Files.Single(f => f.Path == "mod.txt").Hunks.Any(h => h.OldCount == 0 || h.NewCount == 0),
            "zero-context export emits minimal zero-count ranges where lines are inserted or deleted");
        store.CreateBranch("compact", g0);
        var compactApplied = store.ApplyUnifiedPatch("compact", g0, compactDocument);
        Check(compactApplied.Published, "zero-context export applies");
        ExpectSameTree(store, g1, compactApplied.Head, "zero-context export round-trips exactly");

        var single = store.ExportUnifiedPatch(g0, g1, "mod.txt");
        var singleDocument = UnifiedPatch.Parse(single);
        Check(singleDocument.Files.Count == 1 && singleDocument.Files[0].Path == "mod.txt",
            "single-path export selects only that file section");
        store.CreateBranch("single", g0);
        var singleApplied = store.ApplyUnifiedPatch("single", g0, singleDocument);
        Check(singleApplied.Published && ReadBytes(store, singleApplied.Head, "mod.txt").SequenceEqual(ReadBytes(store, g1, "mod.txt")) &&
            ReadBytes(store, singleApplied.Head, "keep.txt").SequenceEqual(ReadBytes(store, g0, "keep.txt")),
            "single-path export applies only its own file");

        var lfPatch = store.ExportUnifiedPatch(g0, g1, "crlf.txt", new UnifiedPatchExportOptions { NewLine = UnifiedPatchNewLine.Lf });
        Check(!lfPatch.Contains("\r\n", StringComparison.Ordinal) && UnifiedPatch.Parse(lfPatch).Files.Count == 1,
            "explicit LF export uses LF transport even for a CRLF file");
        store.CreateBranch("lf", g0);
        var lfApplied = store.ApplyUnifiedPatch("lf", g0, lfPatch);
        Check(lfApplied.Published && ReadBytes(store, lfApplied.Head, "crlf.txt").SequenceEqual(ReadBytes(store, g1, "crlf.txt")),
            "an LF-transported patch still preserves the target file's CRLF style");

        var selected = store.ExportUnifiedPatch(g0, g1, new UnifiedPatchExportOptions { Paths = new[] { "mod.txt", Path.Combine("added", "new.txt") } });
        Check(UnifiedPatch.Parse(selected).Files.Select(f => f.Path).SequenceEqual(new[] { Path.Combine("added", "new.txt"), "mod.txt" }),
            "explicit path selection exports exactly those changed files");
    }

    // ----------------------------------------------------------------------------------------- helpers
    private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

    private static void WriteBytes(string directory, string relative, string text) =>
        File.WriteAllBytes(Path.Combine(directory, relative), Utf8(text));

    private static byte[] ReadBytes(SnapshotStore store, GenerationId id, string path)
    {
        using var stream = store.OpenRead(id, path);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static int GenerationCount(SnapshotStore store) =>
        Directory.GetDirectories(Path.Combine(store.Root, "generations")).Length;

    private static void ExpectBytes(SnapshotStore store, GenerationId id, string path, byte[] expected, string label) =>
        Check(ReadBytes(store, id, path).SequenceEqual(expected), label);

    private static void ExpectGone(SnapshotStore store, GenerationId id, string path) =>
        Check(store.Manifest(id).GetEntry(path) == null, "the generation omits " + path);

    private static void ExpectDirectory(SnapshotStore store, GenerationId id, string path) =>
        Check(store.Manifest(id).GetEntry(path) is { Kind: EntryKind.Directory }, "the generation stores directory " + path);

    private static void ExpectSameTree(SnapshotStore store, GenerationId expected, GenerationId actual, string label)
    {
        var left = store.Manifest(expected);
        var right = store.Manifest(actual);
        string[] filesLeft = left.Entries.Where(e => e.Kind == EntryKind.File).Select(e => e.RelativePath)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        string[] filesRight = right.Entries.Where(e => e.Kind == EntryKind.File).Select(e => e.RelativePath)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        string[] dirsLeft = left.Entries.Where(e => e.Kind == EntryKind.Directory).Select(e => e.RelativePath)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        string[] dirsRight = right.Entries.Where(e => e.Kind == EntryKind.Directory).Select(e => e.RelativePath)
            .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        bool bytes = filesLeft.SequenceEqual(filesRight, StringComparer.Ordinal) &&
            filesLeft.All(p => ReadBytes(store, expected, p).SequenceEqual(ReadBytes(store, actual, p)));
        Check(bytes && dirsLeft.SequenceEqual(dirsRight, StringComparer.Ordinal), label);
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("UnifiedPatchChecks: " + label);
        Console.WriteLine("PASS unified patch: " + label);
    }

    private static Exception? Capture(Action action)
    {
        try { action(); return null; }
        catch (Exception error) { return error; }
    }

    private static void Reject<T>(string label, Action action) where T : Exception
    {
        var error = Capture(action);
        Check(error is T, label + (error == null ? " (no error)" : " (got " + error.GetType().Name + ": " + error.Message + ")"));
    }
}
