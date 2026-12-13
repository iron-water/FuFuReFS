using FuFuReFS;

// Fixtures here are plain directories only: no links, so every check runs on any volume.
internal static partial class FeatureChecks
{
    internal static void Basics(DirectoryInfo fixture)
    {
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        var physical = new CloneOptions { Mode = CloneMode.PhysicalCopy };

        // CollectTimings adds optional diagnostics; the six positional report values stay intact.
        var timedSrc = fixture.CreateSubdirectory("timing-src");
        for (int i = 0; i < 8; i++) File.WriteAllBytes(Path.Combine(timedSrc.FullName, $"t{i}.bin"), new byte[4096 + i]);
        var timed = ReFS.CloneDirectory(timedSrc.FullName, Path.Combine(fixture.FullName, "timing-dst"), physical with { CollectTimings = true });
        var (files, directories, links, cloned, copied, fallbacks) = timed;
        Check(files == 8 && directories == 1 && links == 0 && cloned == 0 && copied == 8 * 4096 + 28 && fallbacks == 0,
            "six-value CloneReport deconstruction still matches the positional parameters");
        if (timed.Timings is not { } timing) throw new InvalidOperationException("CollectTimings must populate CloneReport.Timings");
        Check(timing.Elapsed > TimeSpan.Zero && timing.EntriesEnumerated == 8, "CollectTimings fills CloneReport.Timings.Elapsed");
        Check(ReFS.CloneDirectory(timedSrc.FullName, Path.Combine(fixture.FullName, "untimed-dst"), physical).Timings is null,
            "timings stay null unless requested");

        // An equal-length rewrite with a restored mtime: the fast path skips it, VerifyContents repairs it.
        var verifySrc = fixture.CreateSubdirectory("verify-src");
        string verifyFile = Path.Combine(verifySrc.FullName, "same.txt");
        var stamp = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.WriteAllText(verifyFile, "AAAA");
        File.SetLastWriteTimeUtc(verifyFile, stamp);
        string verifyDst = Path.Combine(fixture.FullName, "verify-dst");
        ReFS.SyncDirectory(verifySrc.FullName, verifyDst, physical);
        string mirrorFile = Path.Combine(verifyDst, "same.txt");
        File.WriteAllText(mirrorFile, "BBBB");
        File.SetLastWriteTimeUtc(mirrorFile, stamp);
        var quick = ReFS.SyncDirectory(verifySrc.FullName, verifyDst, physical);
        Check(quick.Files == 0 && quick.UnchangedFiles == 1 && File.ReadAllText(mirrorFile) == "BBBB",
            "matching length and timestamp alone still skip the destination rewrite");
        var verified = ReFS.SyncDirectory(verifySrc.FullName, verifyDst, physical with { VerifyContents = true });
        Check(verified.Files == 1 && File.ReadAllText(mirrorFile) == "AAAA", "VerifyContents repairs a same-length same-timestamp rewrite");

        // Include/Exclude prune unrelated roots and excluded directories instead of cloning then deleting.
        var globSrc = fixture.CreateSubdirectory("glob-src");
        Directory.CreateDirectory(Path.Combine(globSrc.FullName, "src", "sub"));
        Directory.CreateDirectory(Path.Combine(globSrc.FullName, "src", "obj"));
        Directory.CreateDirectory(Path.Combine(globSrc.FullName, "tests"));
        File.WriteAllText(Path.Combine(globSrc.FullName, "src", "a.txt"), "a");
        File.WriteAllText(Path.Combine(globSrc.FullName, "src", "sub", "b.txt"), "b");
        File.WriteAllText(Path.Combine(globSrc.FullName, "src", "obj", "skip.txt"), "skip");
        File.WriteAllText(Path.Combine(globSrc.FullName, "tests", "t.txt"), "t");
        File.WriteAllText(Path.Combine(globSrc.FullName, "root.txt"), "root");
        string globDst = Path.Combine(fixture.FullName, "glob-dst");
        var pruned = ReFS.CloneDirectory(globSrc.FullName, globDst, physical with { Include = ["src/**"], Exclude = ["**/obj/**"] });
        Check(pruned.Files == 2 && Directory.GetFiles(globDst, "*", SearchOption.AllDirectories).Length == 2 &&
              File.ReadAllText(Path.Combine(globDst, "src", "a.txt")) == "a" &&
              File.ReadAllText(Path.Combine(globDst, "src", "sub", "b.txt")) == "b",
            "Include=src/** with Exclude=**/obj/** clones exactly the two matching files");

        // Materialize a deliberately omitted directory from the same stable source.
        var baseSrc = fixture.CreateSubdirectory("base-src");
        File.WriteAllText(Path.Combine(baseSrc.FullName, "top.txt"), "top");
        string clone = Path.Combine(fixture.FullName, "base-dst");
        Directory.CreateDirectory(Path.Combine(baseSrc.FullName, "docs", "guide"));
        File.WriteAllText(Path.Combine(baseSrc.FullName, "docs", "readme.md"), "v1");
        File.WriteAllText(Path.Combine(baseSrc.FullName, "docs", "guide", "intro.md"), "intro");
        ReFS.CloneDirectory(baseSrc.FullName, clone, physical with { Exclude = ["docs"] });
        ReFS.MaterializeSubtree(baseSrc.FullName, clone, "docs");
        Check(File.ReadAllText(Path.Combine(clone, "docs", "guide", "intro.md")) == "intro" &&
              File.ReadAllText(Path.Combine(clone, "docs", "readme.md")) == "v1" &&
              File.ReadAllText(Path.Combine(clone, "top.txt")) == "top",
            "MaterializeSubtree adds a new directory under an existing clone and leaves the rest alone");
    }
}
