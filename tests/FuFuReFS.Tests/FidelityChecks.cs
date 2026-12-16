using System.Diagnostics;
using FuFuReFS;

// Opt-in fidelity clone checks: hard-link groups inside the copy, directory metadata, link boundaries and cleanup.
internal static class FidelityChecks
{
    internal static void Run(DirectoryInfo fixture)
    {
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
        static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            catch (AggregateException e) when (e.Flatten().InnerExceptions.All(inner => inner is T)) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name);
        }

        var physical = new CloneOptions { Mode = CloneMode.PhysicalCopy, MaxParallelism = 2 };
        var source = fixture.CreateSubdirectory("fidelity-src");
        var deep = source.CreateSubdirectory("deep");
        var empty = source.CreateSubdirectory("empty");
        var outside = fixture.CreateSubdirectory("fidelity-outside");

        // Three names for one file: first.bin at the root and two members below deep.
        string first = Path.Combine(source.FullName, "first.bin");
        var bytes = new byte[64 * 1024 + 7];
        new Random(19).NextBytes(bytes);
        File.WriteAllBytes(first, bytes);
        string second = Path.Combine(deep.FullName, "second.bin");
        string third = Path.Combine(deep.FullName, "third.bin");
        HardLink(second, first);
        HardLink(third, first);
        File.WriteAllText(Path.Combine(deep.FullName, "single.bin"), "single");
        DirectoryLink(Path.Combine(source.FullName, "external"), outside.FullName);
        // A fourth name for the same file lives outside the tree and must neither join nor anchor the group.
        string outsideLink = Path.Combine(outside.FullName, "outside-link.bin");
        HardLink(outsideLink, first);
        if (!OperatingSystem.IsWindows())
        {
            // A symbolic link that names a member of the group must stay a link, never become a hard-link member.
            File.CreateSymbolicLink(Path.Combine(source.FullName, "relative-link"), Path.Combine("deep", "second.bin"));
            // A directory mode a plain clone does not carry: group access without world access.
            File.SetUnixFileMode(deep.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        int linkCount = OperatingSystem.IsWindows() ? 1 : 2;
        int sinkEntries = 6 + linkCount;

        var fileStamp = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var directoryStamp = new DateTime(2024, 12, 11, 10, 9, 8, DateTimeKind.Utc);
        var outsideStamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(first, fileStamp);
        Directory.SetLastWriteTimeUtc(outside.FullName, outsideStamp);
        foreach (var directory in new[] { deep, empty, source })
            Directory.SetLastWriteTimeUtc(directory.FullName, directoryStamp);

        string copy = Path.Combine(fixture.FullName, "fidelity-dst");
        var report = ReFS.CloneDirectoryFidelity(source.FullName, copy, physical);
        Check(report.CloneResult.Files == 4 && report.CloneResult.Directories == 3 && report.CloneResult.Links == linkCount,
            "a fidelity clone copies every file, directory and link of the source");
        Check(report.HardLinks == FidelityHardLinks.Preserve && report.HardLinkGroups == 1 && report.HardLinksCreated == 2 &&
              report.HardLinkCopiesKept == 0 && report.HardLinkIdentityFailures == 0 && report.HardLinkUnavailableReason is null,
            "three source names for one file become one hard-link group inside the copy");
        string copiedFirst = Path.Combine(copy, "first.bin");
        string copiedSecond = Path.Combine(copy, "deep", "second.bin");
        string copiedThird = Path.Combine(copy, "deep", "third.bin");
        Check(File.ReadAllBytes(copiedFirst).SequenceEqual(bytes) && File.ReadAllBytes(copiedSecond).SequenceEqual(bytes) &&
              File.ReadAllBytes(copiedThird).SequenceEqual(bytes), "every member of the folded group keeps the source bytes");
        Check(File.GetLastWriteTimeUtc(copiedFirst) == fileStamp && File.GetLastWriteTimeUtc(copiedSecond) == fileStamp,
            "a folded member keeps the source file timestamp");

        // Read the restored directory metadata before anything writes into the copy again.
        Check(report.DirectoriesTimestamped == 3 && Directory.GetLastWriteTimeUtc(copy) == directoryStamp &&
              Directory.GetLastWriteTimeUtc(Path.Combine(copy, "deep")) == directoryStamp &&
              Directory.GetLastWriteTimeUtc(Path.Combine(copy, "empty")) == directoryStamp,
            "directory timestamps are restored deepest first, including the clone root");
        Check(Directory.GetLastWriteTimeUtc(outside.FullName) == outsideStamp,
            "restoring directory metadata never follows a cloned junction to its external target");
        Check(File.ReadAllBytes(outsideLink).SequenceEqual(bytes),
            "a link that lives outside the tree never joins or anchors a group in the copy");
        Check(new DirectoryInfo(Path.Combine(copy, "external")).LinkTarget is not null &&
              new DirectoryInfo(Path.Combine(copy, "external")).ResolveLinkTarget(true)!.FullName == outside.FullName,
            "a cloned junction stays a link to its external target");
        if (!OperatingSystem.IsWindows())
        {
            Check(report.DirectoryModesRestored == 3 && File.GetUnixFileMode(Path.Combine(copy, "deep")) == File.GetUnixFileMode(deep.FullName),
                "directory Unix modes are restored on Unix");
            Check(new FileInfo(Path.Combine(copy, "relative-link")).LinkTarget ==
                  new FileInfo(Path.Combine(source.FullName, "relative-link")).LinkTarget,
                "a symbolic link that names a group member stays a symbolic link");
        }

        // Writing through one name must reach the other names of the copy and nothing else.
        File.WriteAllText(copiedSecond, "written through the second member");
        Check(File.ReadAllText(copiedFirst) == "written through the second member" &&
              File.ReadAllText(copiedThird) == "written through the second member",
            "the three names of one group now share one file");
        Check(File.ReadAllBytes(first).SequenceEqual(bytes) && File.ReadAllBytes(second).SequenceEqual(bytes),
            "a hard link inside the copy never links to a source file");

        // A second clone of the same source is another independent copy, not another link to the first.
        string other = Path.Combine(fixture.FullName, "fidelity-dst2");
        var otherReport = ReFS.CloneDirectoryFidelity(source.FullName, other, physical);
        File.WriteAllText(Path.Combine(other, "first.bin"), "written through the other clone");
        Check(otherReport.HardLinksCreated == 2 && File.ReadAllText(copiedFirst) == "written through the second member" &&
              File.ReadAllText(Path.Combine(other, "deep", "third.bin")) == "written through the other clone" &&
              File.ReadAllBytes(first).SequenceEqual(bytes),
            "two fidelity clones of one source never share a file with each other or with the source");

        // HardLinks = Ignore is the plain CloneDirectory behaviour: every name stays an independent file.
        string plain = Path.Combine(fixture.FullName, "fidelity-plain");
        var ignored = ReFS.CloneDirectoryFidelity(source.FullName, plain, physical, new FidelityOptions { HardLinks = FidelityHardLinks.Ignore });
        File.WriteAllText(Path.Combine(plain, "first.bin"), "written in the ignored copy");
        Check(ignored.HardLinkGroups == 0 && ignored.HardLinksCreated == 0 && ignored.CloneResult.Files == 4 &&
              File.ReadAllBytes(Path.Combine(plain, "deep", "second.bin")).SequenceEqual(bytes),
            "HardLinks = Ignore leaves independent copies and reports no group");

        // Require accepts a volume that can link and reports the same group as Preserve.
        string required = Path.Combine(fixture.FullName, "fidelity-required");
        var strict = ReFS.CloneDirectoryFidelity(source.FullName, required, physical, new FidelityOptions { HardLinks = FidelityHardLinks.Require });
        Check(strict.HardLinks == FidelityHardLinks.Require && strict.HardLinkGroups == 1 && strict.HardLinksCreated == 2 &&
              strict.HardLinkCopiesKept == 0,
            "HardLinks = Require preserves and verifies the whole group when the volume allows it");

        // A member pruned by Include/Exclude or Policy is not part of the copy and cannot anchor a group.
        string excluded = Path.Combine(fixture.FullName, "fidelity-excluded");
        var excludedReport = ReFS.CloneDirectoryFidelity(source.FullName, excluded, physical with { Exclude = ["deep/**"] });
        Check(excludedReport.CloneResult.Files == 1 && excludedReport.HardLinkGroups == 0 && excludedReport.HardLinksCreated == 0 &&
              !Directory.Exists(Path.Combine(excluded, "deep")),
            "an excluded directory drops its members before any group can form");
        string policy = Path.Combine(fixture.FullName, "fidelity-policy");
        var policyReport = ReFS.CloneDirectoryFidelity(source.FullName, policy,
            physical with { Policy = path => path == Path.Combine("deep", "third.bin") ? EntryPolicy.Exclude : EntryPolicy.Track });
        Check(policyReport.CloneResult.Files == 3 && policyReport.HardLinkGroups == 1 && policyReport.HardLinksCreated == 1 &&
              !File.Exists(Path.Combine(policy, "deep", "third.bin")),
            "an entry excluded by Policy is skipped by the group scan as well");

        // A manifest sink still records every name of a folded group.
        var sink = new ManifestSink();
        string withSink = Path.Combine(fixture.FullName, "fidelity-sink");
        var sinkReport = ReFS.CloneDirectoryFidelity(source.FullName, withSink, physical with { ManifestSink = sink });
        var built = sink.Build();
        Check(sink.Count == sinkEntries && sinkReport.HardLinksCreated == 2 && built.GetEntry("first.bin") != null &&
              built.GetEntry(Path.Combine("deep", "second.bin")) != null && built.GetEntry(Path.Combine("deep", "third.bin")) != null &&
              built.CompareDirectory(withSink).Count == 0,
            "a manifest sink records every folded name and still matches the finished copy");

        // Directory timestamps follow the caller's timestamp switches.
        string untimed = Path.Combine(fixture.FullName, "fidelity-untimed");
        var untimedReport = ReFS.CloneDirectoryFidelity(source.FullName, untimed, physical,
            new FidelityOptions { PreserveDirectoryTimestamps = false });
        Check(untimedReport.DirectoriesTimestamped == 0 && Directory.GetLastWriteTimeUtc(Path.Combine(untimed, "deep")) != directoryStamp,
            "PreserveDirectoryTimestamps = false leaves the copy's own directory times");
        string ephemeral = Path.Combine(fixture.FullName, "fidelity-ephemeral");
        var ephemeralReport = ReFS.CloneDirectoryFidelity(source.FullName, ephemeral, physical with { PreserveTimestamps = false });
        Check(ephemeralReport.DirectoriesTimestamped == 0 && ephemeralReport.HardLinksCreated == 2 &&
              Directory.GetLastWriteTimeUtc(Path.Combine(ephemeral, "deep")) != directoryStamp,
            "CloneOptions.PreserveTimestamps = false skips directory timestamps and still folds by length");

        // Rejected requests leave everything they did not create alone.
        Reject<IOException>(() => ReFS.CloneDirectoryFidelity(source.FullName, copy, physical));
        Check(File.ReadAllText(copiedFirst) == "written through the second member", "an existing destination survives a rejected fidelity clone");
        Reject<IOException>(() => ReFS.CloneDirectoryFidelity(source.FullName, Path.Combine(source.FullName, "nest"), physical));
        Check(!Directory.Exists(Path.Combine(source.FullName, "nest")), "an overlapping destination is rejected before anything is created");
        Reject<IOException>(() => ReFS.CloneDirectoryFidelity(Path.Combine(fixture.FullName, "missing"), Path.Combine(fixture.FullName, "nope"), physical));
        Reject<ArgumentOutOfRangeException>(() => ReFS.CloneDirectoryFidelity(source.FullName, Path.Combine(fixture.FullName, "bad-mode"), physical,
            new FidelityOptions { HardLinks = (FidelityHardLinks)42 }));
        string never = Path.Combine(fixture.FullName, "never");
        Reject<OperationCanceledException>(() => ReFS.CloneDirectoryFidelity(source.FullName, never, physical, null, new CancellationToken(true)));
        Check(!Directory.Exists(never), "an undefined hard-link mode or a cancelled request creates no destination");
        if (OperatingSystem.IsWindows())
        {
            using (File.Open(Path.Combine(source.FullName, "deep", "single.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Reject<IOException>(() => ReFS.CloneDirectoryFidelity(source.FullName, Path.Combine(fixture.FullName, "blocked"), physical));
            Check(!Directory.Exists(Path.Combine(fixture.FullName, "blocked")) && Directory.Exists(deep.FullName),
                "a failed fidelity clone removes its own partial output only");
        }
    }

    private static void HardLink(string link, string existing)
    {
        if (!OperatingSystem.IsWindows()) { Run("/bin/ln", existing, link); return; }
        Mklink("/H", link, existing);
    }

    private static void DirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        Mklink("/J", link, target);
    }

    private static void Mklink(string option, string link, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            Arguments = $"/d /v:off /c mklink {option} \"%TEST_LINK%\" \"%TEST_TARGET%\""
        };
        start.Environment["TEST_LINK"] = link;
        start.Environment["TEST_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new IOException("Could not start cmd.exe");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Could not create a link fixture with mklink " + option);
    }

    private static void Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + program);
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Could not create a link fixture with " + program);
    }
}
